using ImGuiNET;

using System.Diagnostics;
using System.Linq;
using Engine.Graphics;
using StbImageSharp;
using GLEnum = Silk.NET.OpenGL.GLEnum;
using InternalFormat = Silk.NET.OpenGL.InternalFormat;
using PixelFormat = Silk.NET.OpenGL.PixelFormat;
using PixelType = Silk.NET.OpenGL.PixelType;
using TextureParameterName = Silk.NET.OpenGL.TextureParameterName;
using TextureTarget = Silk.NET.OpenGL.TextureTarget;
using TextureUnit = Silk.NET.OpenGL.TextureUnit;

namespace Editor.Graphics;


public class ExplorerTab : IEditorTab {

    private enum CreateKind {
        Scene, Prefab,
        Material, MaterialUnlit, MaterialTransparent, MaterialSkybox,
        MaterialSkyboxProcedural, MaterialSkyboxClouds,
        Shader, ShaderUnlit, ShaderTransparent, ShaderSkybox,
        Texture, HdrTexture, Font, Audio, Folder, Mesh,
    }
    private static bool _createPopupRequested;
    private static string _createDirectory = string.Empty;
    private static string _createName = string.Empty;
    private static string _createExtension = string.Empty;
    private static string? _createSource;
    private static PrimitiveTypes _createPrimitive;
    private static CreateKind _createKind;
    private static string? _renamePath;
    private static string _renameName = string.Empty;
    private static bool _renamePopupRequested;

    /// <summary>Left folder tree width, dragged with the splitter.</summary>
    private static float _treeWidth = 200f;
    private static string _selectedFolder = string.Empty;
    private static string? _selectedFile;
    /// <summary>Substring filter for the files pane; empty shows everything.</summary>
    private static string _search = string.Empty;
    /// <summary>Files pane layout: list rows with icons, or a tile grid with icon + name.</summary>
    private static bool _gridView = true;
    private static readonly HashSet<string> _forceOpen = new(StringComparer.OrdinalIgnoreCase);
    private static string? _pendingReveal;
    private static bool _scrollToSelection;
    /// <summary>Scroll the folder tree to the revealed folder once, so a deep reveal cannot
    /// land on a folder that is open but scrolled out of sight.</summary>
    private static bool _scrollTreeToSelection;
    /// <summary>Frames of window-focus requests left. One request is not enough: docks only
    /// settle after their first frame, and the node then re-selects whichever tab was
    /// selected before it — so a reveal that raised this tab on frame one was covered again
    /// by the previously visible tab and looked like it did nothing.</summary>
    private static int _focusFrames;

    /// <summary>Path revealed from elsewhere (inspector asset slot, "Reveal in Explorer");
    /// it is tinted for a moment so the eye can find it without changing the selection colour.</summary>
    private static string? _revealFlashPath;
    private static DateTime _revealFlashUntil;
    private static readonly Vector4 RevealFlashColor = new(0.30f, 0.72f, 0.55f, 0.55f);

    /// <summary>File queued for deletion; the two-step confirm keeps Del from being destructive.</summary>
    private static string? _deletePath;
    private static int _deleteReferences = -1;
    private static bool _deletePopupRequested;

    public string Name { get; set; } = "Explorer";
    public bool isActive { get; set; } = true;
    //static readonly string RootPath = Path.GetFullPath("src");

    //static string pathSelected = string.Empty;


    public void Draw () {
        /// Raising the tab has to happen before Begin: SetNextWindowFocus selects the tab in
        /// its dock node, while SetWindowFocus() after Begin only focuses an already visible
        /// window. A reveal fired from another panel (inspector slot, menu) usually happens
        /// while a sibling tab is on top; only the next-window form actually switches to it.
        if (_focusFrames > 0) ImGui.SetNextWindowFocus();

        ImGui.Begin("Explorer", EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        if (_focusFrames > 0) {
            ImGui.SetWindowFocus();
            _focusFrames--;
        }

        if (string.IsNullOrEmpty(_selectedFolder) || !Directory.Exists(_selectedFolder))
            _selectedFolder = Dirs.AssetsPath;

        ApplyPendingReveal();

        Vector2 avail = ImGui.GetContentRegionAvail();
        float maxTreeWidth = MathF.Max(150f, avail.X - 120f);
        _treeWidth = Math.Clamp(_treeWidth, 80f, maxTreeWidth);

        /// Tighter gutters: tree rows need far less padding than the default window.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(3f, 3f));
        ImGui.PushStyleVar(ImGuiStyleVar.IndentSpacing, 9f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(3f, ImGui.GetStyle().FramePadding.Y));
        ImGui.BeginChild("##ExplorerTree", new Vector2(_treeWidth, avail.Y));
        DrawFolderTree();
        ImGui.EndChild();
        ImGui.PopStyleVar(3);

        ImGui.SameLine(0f, 2f);
        DrawSplitter(avail, maxTreeWidth);
        ImGui.SameLine(0f, 2f);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(3f, 3f));
        ImGui.BeginChild("##ExplorerFiles", new Vector2(0f, avail.Y));
        DrawFilesPane();
        ImGui.EndChild();
        ImGui.PopStyleVar();

        DrawPendingPopups();

        ImGui.End();
    }

    private void DrawSplitter (Vector2 avail, float maxTreeWidth) {
        ImGui.InvisibleButton("##ExplorerSplitter", new Vector2(4f, avail.Y));

        bool active = ImGui.IsItemActive();
        bool hovered = ImGui.IsItemHovered();
        if (active)
            _treeWidth = Math.Clamp(_treeWidth + ImGui.GetIO().MouseDelta.X, 80f, maxTreeWidth);
        if (hovered || active)
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);

        uint color = ImGui.GetColorU32(active || hovered ? ImGuiCol.ButtonActive : ImGuiCol.Separator);
        ImGui.GetWindowDrawList().AddRectFilled(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), color);
    }

    private void DrawFolderTree () {
        /// Each project contributes a top-level node: Engine, Editor, and the game. Every root
        /// is writable — assets may be added straight into the engine or editor project.
        bool any = false;
        foreach (AssetRoot root in AssetRoots.All) {
            DrawFolderNode(root.Path, root.Name);
            any = true;
        }
        if (!any) ImGui.TextDisabled("No folders");

        if (!string.Equals(Path.GetFullPath(Dirs.Scenes), Path.GetFullPath(Path.Combine(Dirs.AssetsPath, "Scenes")), StringComparison.OrdinalIgnoreCase)
            && AssetRoots.Containing(Dirs.Scenes) is null)
            DrawFolderNode(Dirs.Scenes, "Project Scenes");

        /// Right-clicking the empty part of the tree creates into the selected folder,
        /// so assets can be made without first switching to the files pane. The menu opens
        /// on every folder — a read-only repository root or an active search only makes the
        /// creation entries unavailable, it must not swallow the right-click.
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextWindow("##ExplorerTreeCreateContext",
                ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems)) {
            EditorUI.AutoClosePopup();
            if (AssetRoots.IsReadOnly(_selectedFolder)) {
                if (ImGui.MenuItem("Read-only repository — creation is disabled", "", false, false)) { }
            } else if (_search.Length == 0) {
                DrawCreateContext(string.IsNullOrEmpty(_selectedFolder) ? Dirs.AssetsPath : _selectedFolder);
            } else if (ImGui.MenuItem("Create (clear the search first)", "", false, false)) { }
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();

        _forceOpen.Clear();
        _scrollTreeToSelection = false;
    }

    private void DrawFolderNode (string path, string label) {
        if (_forceOpen.Contains(path)) ImGui.SetNextItemOpen(true);

        /// Anything with contents can be unfolded — folders holding only files included.
        /// They used to be drawn as leaves, which left half of the tree without a triangle.
        bool hasEntries = HasVisibleEntries(path);
        bool current = string.Equals(Path.GetFullPath(path), Path.GetFullPath(_selectedFolder), StringComparison.OrdinalIgnoreCase);
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        /// The files pane always reflected the selection, but the tree row never highlighted —
        /// after a reveal the folder was open yet invisible as "the one you are looking at".
        if (current) flags |= ImGuiTreeNodeFlags.Selected;
        if (!hasEntries) flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;

        bool open = ImGui.TreeNodeEx(label, flags);
        if (current && _scrollTreeToSelection) ImGui.SetScrollHereY(0.35f);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen()) SelectFolder(path);

        if (!AssetRoots.IsReadOnly(path)) DrawFolderDropTarget(path);

        /// Creating assets is an empty-space gesture (at the selected folder); right-clicking
        /// a folder row only acts on that folder.
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextItem($"##FolderContext_{path}")) {
            EditorUI.AutoClosePopup();
            if (AssetRoots.IsReadOnly(path)) {
                if (ImGui.MenuItem("Rename (read-only)", "", false, false)) { }
            } else if (ImGui.MenuItem("Rename")) {
                QueueRename(path);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();

        if (open && hasEntries) {
            foreach (string dir in Directory.GetDirectories(path)) {
                string name = Path.GetFileName(dir);
                if (IsHiddenDirectory(name)) continue;
                DrawFolderNode(dir, name);
            }
            /// Files stay in the files pane — the tree is the folder outline only, so
            /// expanding a folder never buries its siblings under a file list.
            ImGui.TreePop();
        }
    }

    private static bool IsHiddenDirectory (string name) {
        return string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the tree draws children under this folder (folders only).</summary>
    private static bool HasVisibleEntries (string path) {
        foreach (string dir in Directory.GetDirectories(path))
            if (!IsHiddenDirectory(Path.GetFileName(dir))) return true;
        return false;
    }

    private void DrawFilesPane () {
        if (!Directory.Exists(_selectedFolder)) {
            ImGui.TextDisabled("No folder selected");
            return;
        }

        /// The path/search toolbar is part of the pane frame, not of the file list: it stays
        /// put while the files below scroll.
        DrawPathAndSearchBar();
        ImGui.Separator();

        ImGui.BeginChild("##ExplorerFilesScroll", new Vector2(0f, 0f));

        bool any = _search.Length > 0 ? DrawSearchResults() : DrawFolderContents();
        if (!any) ImGui.TextDisabled(_search.Length == 0 ? "Empty folder" : "No matches");

        _scrollToSelection = false;

        Vector2 remaining = ImGui.GetContentRegionAvail();
        ImGui.InvisibleButton("##ExplorerFilesDrop", new Vector2(-1f, MathF.Max(4f, remaining.Y)));
        DrawFolderDropTarget(_selectedFolder);

        /// The drop zone covers every pixel below the files, which is the empty space of
        /// this pane. It must be the popup's owner: a window-level popup with
        /// NoOpenOverItems is suppressed over an item like this invisible button, so
        /// right-clicking the blank area used to do nothing. During a search the pane lists
        /// results from the whole tree rather than one folder, so only the asset *creation*
        /// entries are unavailable there — the menu itself still opens.
        if (!AssetRoots.IsReadOnly(_selectedFolder)) {
            EditorUI.PushPopupStyle();
            if (ImGui.BeginPopupContextItem("##ExplorerCreateContext")) {
                EditorUI.AutoClosePopup();
                if (_search.Length == 0) {
                    DrawCreateContext(_selectedFolder);
                } else {
                    if (ImGui.MenuItem("Clear Search")) {
                        _search = string.Empty;
                        _searchResultsFor = null;
                    }
                    if (ImGui.MenuItem("Create (clear the search first)", "", false, false)) { }
                }
                ImGui.EndPopup();
            }
            EditorUI.PopPopupStyle();
        } else {
            /// Read-only repository folders still get their right-click menu; only the
            /// creation entries are unavailable. Swallowing the click here made half the
            /// tree feel dead.
            EditorUI.PushPopupStyle();
            if (ImGui.BeginPopupContextItem("##ExplorerCreateContextReadOnly")) {
                EditorUI.AutoClosePopup();
                if (ImGui.MenuItem("Read-only repository — creation is disabled", "", false, false)) { }
                if (ImGui.MenuItem("Clear Search", "", false, _search.Length > 0)) {
                    _search = string.Empty;
                    _searchResultsFor = null;
                }
                ImGui.EndPopup();
            }
            EditorUI.PopPopupStyle();
        }

        ImGui.EndChild();

        /// Rename/delete shortcuts belong to the file pane; checking hover protects them
        /// from firing while another panel (or a text field) owns the keyboard.
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
            HandleFileShortcuts();
    }

    /// <summary>F2 renames, Delete removes the selected file.</summary>
    private static void HandleFileShortcuts () {
        if (ImGui.GetIO().WantTextInput) return;

        if (ImGui.IsKeyPressed(ImGuiKey.F2)) {
            string? target = _selectedFile;
            if (target is null && _search.Length == 0
                && AssetRoots.Containing(_selectedFolder) is { } root
                && !string.Equals(Path.GetFullPath(_selectedFolder), Path.GetFullPath(root.Path), StringComparison.OrdinalIgnoreCase))
                target = _selectedFolder;
            if (target is not null && (File.Exists(target) || Directory.Exists(target))) QueueRename(target);
            return;
        }

        if (_selectedFile is { } file && File.Exists(file)
            && (ImGui.IsKeyPressed(ImGuiKey.Delete) || ImGui.IsKeyPressed(ImGuiKey.Backspace)))
            QueueDelete(file);
    }

    /// <summary>The selected folder's subfolders and files.</summary>
    private bool DrawFolderContents () {
        if (_gridView) return DrawGridContents();

        bool any = false;
        foreach (string dir in Directory.GetDirectories(_selectedFolder)) {
            string name = Path.GetFileName(dir);
            any = true;
            bool selected = string.Equals(_selectedFile, dir, StringComparison.OrdinalIgnoreCase);
            if (DrawAssetListRow(dir, name, selected)) {
                /// Click selects the folder; opening it is the double-click gesture below.
                _selectedFile = dir;
                EditorUI.SelectAsset(null);
            }
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                SelectFolder(dir);

            if (ImGui.BeginDragDropSource()) {
                EditorUI.SetAssetDragPayload(dir);
                ImGui.TextUnformatted(name);
                ImGui.EndDragDropSource();
            }

            EditorUI.PushPopupStyle();
            if (ImGui.BeginPopupContextItem($"##FileFolderContext_{dir}")) {
                EditorUI.AutoClosePopup();
                if (ImGui.MenuItem("Reveal in Explorer")) {
                    RevealInWindowsExplorer(dir);
                    ImGui.CloseCurrentPopup();
                }
                if (ImGui.MenuItem("Rename")) {
                    QueueRename(dir);
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndPopup();
            }
            EditorUI.PopPopupStyle();
        }

        foreach (string file in Directory.GetFiles(_selectedFolder)) {
            string name = Path.GetFileName(file);
            any = true;
            bool selected = string.Equals(_selectedFile, file, StringComparison.OrdinalIgnoreCase);
            if (DrawAssetListRow(file, name, selected)) OnFileSelected(file);
            if (selected && _scrollToSelection) {
                ImGui.SetScrollHereY();
                _scrollToSelection = false;
            }
            DrawFileRowActions(file, name);
        }

        return any;
    }

    /// <summary>
    /// One list row: icon chip, then the name, drawn over a full-width Selectable so the
    /// highlight spans the pane. Returns true when the row was clicked.
    /// </summary>
    private static bool DrawAssetListRow (string path, string label, bool selected) {
        float rowHeight = ImGui.GetTextLineHeight() + 6f;
        float width = ImGui.GetContentRegionAvail().X;
        Vector2 min = ImGui.GetCursorScreenPos();
        ImGui.PushID(path);
        bool flashing = IsFlashing(path);
        if (flashing) PushFlashColors();
        bool clicked = ImGui.Selectable("##AssetRow", selected, ImGuiSelectableFlags.AllowDoubleClick,
            new Vector2(width, rowHeight));
        if (flashing) ImGui.PopStyleColor(3);
        Vector2 rowMin = ImGui.GetItemRectMin();
        float iconWidth = AssetIcons.DrawRowIcon(rowMin, rowHeight, path);
        ImGui.GetWindowDrawList().AddText(
            new Vector2(rowMin.X + iconWidth, rowMin.Y + (rowHeight - ImGui.GetTextLineHeight())*0.5f),
            ImGui.GetColorU32(ImGuiCol.Text), label);
        ImGui.PopID();
        return clicked;
    }

    /// <summary>Tile layout: icon above the name, as many columns as the pane width fits.</summary>
    private bool DrawGridContents () {
        List<string> entries = new();
        foreach (string dir in Directory.GetDirectories(_selectedFolder))
            if (!IsHiddenDirectory(Path.GetFileName(dir))) entries.Add(dir);
        entries.AddRange(Directory.GetFiles(_selectedFolder));
        if (entries.Count == 0) return false;

        const float spacing = 4f;
        const float minCellWidth = 88f;
        const float cellHeight = 100f;

        /// Reserve the scrollbar before choosing a column count: ImGui reports the full
        /// width until the bar is actually shown, so counting columns from it made the
        /// last column of a row wrap one entry too early once the grid overflowed.
        float available = ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ScrollbarSize;
        if (available < minCellWidth) available = minCellWidth;

        /// Spread the cells across the whole row instead of leaving the leftover width as
        /// dead space at the right edge.
        int columns = Math.Max(1, (int)((available + spacing)/(minCellWidth + spacing)));
        float cellWidth = (available - spacing*(columns - 1))/columns;

        int index = 0;
        void AdvanceCell () {
            if (++index % columns != 0) ImGui.SameLine(0f, spacing);
        }

        foreach (string path in entries) {
            bool isDirectory = Directory.Exists(path);
            string name = Path.GetFileName(path);

            bool selected = string.Equals(_selectedFile, path, StringComparison.OrdinalIgnoreCase);
            bool flashing = IsFlashing(path);
            ImGui.PushID(path);

            Vector2 min = ImGui.GetCursorScreenPos();
            bool clicked = ImGui.InvisibleButton("##AssetCell", new Vector2(cellWidth, cellHeight));
            bool hovered = ImGui.IsItemHovered();
            if (selected && _scrollToSelection) {
                ImGui.SetScrollHereY(0.35f);
                _scrollToSelection = false;
            }
            Vector2 max = min + new Vector2(cellWidth, cellHeight);
            ImDrawListPtr draw = ImGui.GetWindowDrawList();

            if (flashing) draw.AddRectFilled(min, max, ImGui.GetColorU32(RevealFlashColor), 6f);
            else if (selected) draw.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.Header), 6f);
            else if (hovered) draw.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.HeaderHovered), 6f);

            float iconSize = Math.Clamp(cellWidth*0.46f, 32f, 56f);
            Vector2 iconMin = new(min.X + (cellWidth - iconSize)*0.5f, min.Y + 6f);
            Vector2 iconMax = iconMin + new Vector2(iconSize, iconSize);

            /// Materials and shaders show a lit sphere render of the asset; image assets show
            /// a downscaled copy of the file; everything else keeps the procedural type chip.
            Preview? preview = isDirectory ? null : PreviewOf(path);
            uint sphere = !isDirectory && AssetSpherePreview.IsPreviewable(path)
                ? AssetSpherePreview.TextureFor(path)
                : 0u;
            if (sphere != 0) {
                /// GL textures are bottom-up; flip V so the lit side stays on top. The
                /// thumbnail has a transparent background, so the pane shows through.
                draw.AddImage((IntPtr)sphere, iconMin, iconMax, new Vector2(0f, 1f), new Vector2(1f, 0f));
            } else if (preview is { } thumb) {
                /// Backing panel: a black or transparent thumbnail would otherwise vanish
                /// against the pane; the frame colour keeps its shape readable.
                draw.AddRectFilled(iconMin - new Vector2(1f, 1f), iconMax + new Vector2(1f, 1f),
                    ImGui.GetColorU32(ImGuiCol.FrameBg), 4f);
                float fit = MathF.Min(iconSize/thumb.Width, iconSize/thumb.Height);
                Vector2 size = new(thumb.Width*fit, thumb.Height*fit);
                Vector2 thumbMin = new(iconMin.X + (iconSize - size.X)*0.5f, iconMin.Y + (iconSize - size.Y)*0.5f);
                draw.AddImage((IntPtr)thumb.Handle, thumbMin, thumbMin + size, new Vector2(0f, 0f), new Vector2(1f, 1f));
            } else {
                AssetIcons.Draw(iconMin, iconMax, path);
            }

            DrawCenteredName(draw, name, min.X, cellWidth, iconMax.Y + 4f);

            if (hovered) {
                if (isDirectory) ImGui.SetTooltip(name);
                else ImGui.SetTooltip($"{name}\n{DisplayPathOf(path)}");
            }

            if (clicked) {
                if (isDirectory) {
                    /// Single click selects; double click (below) opens the folder.
                    _selectedFile = path;
                    EditorUI.SelectAsset(null);
                } else OnFileSelected(path);
            }
            if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
                if (isDirectory) SelectFolder(path);
                else if (IsPrefabFile(path)) PrefabTab.OpenPreview(path);
                else if (IsSceneFile(path)) OpenScene(path);
                else if (IsTextAsset(path)) TextEditorTab.OpenFile(path);
            }

            if (ImGui.BeginDragDropSource()) {
                EditorUI.SetAssetDragPayload(path);
                ImGui.TextUnformatted(name);
                ImGui.EndDragDropSource();
            }

            if (!isDirectory) DrawFileRowActions(path, name);
            else {
                EditorUI.PushPopupStyle();
                if (ImGui.BeginPopupContextItem($"##GridFolderContext_{path}")) {
                    EditorUI.AutoClosePopup();
                    if (ImGui.MenuItem("Reveal in Explorer")) {
                        RevealInWindowsExplorer(path);
                        ImGui.CloseCurrentPopup();
                    }
                    if (AssetRoots.IsReadOnly(path)) {
                        if (ImGui.MenuItem("Rename (read-only)", "", false, false)) { }
                    } else if (ImGui.MenuItem("Rename")) {
                        QueueRename(path);
                        ImGui.CloseCurrentPopup();
                    }
                    ImGui.EndPopup();
                }
                EditorUI.PopPopupStyle();
            }

            ImGui.PopID();
            AdvanceCell();
        }
        /// A partial last row leaves the cursor on that row (the loop ended with SameLine),
        /// so the pane's empty-space drop zone / context-menu button below the grid was laid
        /// out beside the last cell instead of under the grid. Right-clicking the blank area
        /// then hit no item and the menu never opened. Close the row here.
        if (entries.Count > 0 && index % columns != 0) ImGui.NewLine();
        return true;
    }

    /// <summary>
    /// A cell's name, horizontally centred over at most two lines. Names that still do
    /// not fit are ellipsized, so the cell edge never slices a glyph in half.
    /// </summary>
    private static void DrawCenteredName (ImDrawListPtr draw, string name, float cellX, float cellWidth, float topY) {
        float maxWidth = cellWidth - 8f;
        string line1 = name;
        string line2 = string.Empty;

        if (ImGui.CalcTextSize(name).X > maxWidth) {
            int split = WrapIndex(name, maxWidth);
            line1 = name[..split].TrimEnd();
            line2 = name[split..].TrimStart();
            line1 = Ellipsize(line1, maxWidth);
            line2 = Ellipsize(line2, maxWidth);
        }

        uint color = ImGui.GetColorU32(ImGuiCol.Text);
        float lineHeight = ImGui.GetTextLineHeight();

        float x1 = cellX + (cellWidth - ImGui.CalcTextSize(line1).X)*0.5f;
        draw.AddText(new Vector2(x1, topY), color, line1);

        if (line2.Length > 0) {
            float x2 = cellX + (cellWidth - ImGui.CalcTextSize(line2).X)*0.5f;
            draw.AddText(new Vector2(x2, topY + lineHeight), color, line2);
        }
    }

    /// <summary>Index at which the text stops fitting the width; prefers breaking after a separator.</summary>
    private static int WrapIndex (string text, float maxWidth) {
        int fit = 1;
        while (fit < text.Length && ImGui.CalcTextSize(text[..(fit + 1)]).X <= maxWidth) fit++;

        for (int i = Math.Min(fit, text.Length - 1); 0 < i && i > fit - 14; i--) {
            if (text[i-1] is ' ' or '_' or '-' or '.') return i;
        }
        return Math.Max(1, Math.Min(fit, text.Length - 1));
    }

    /// <summary>Shortens the text with a trailing ellipsis until it fits the width.</summary>
    private static string Ellipsize (string text, float maxWidth) {
        if (ImGui.CalcTextSize(text).X <= maxWidth) return text;
        const string ellipsis = "...";
        int length = text.Length;
        while (0 < length && ImGui.CalcTextSize(text[..length] + ellipsis).X > maxWidth) length--;
        return length <= 0 ? ellipsis : text[..length].TrimEnd() + ellipsis;
    }

    /// <summary>Drag source, context menu and double-click open shared by every file row.</summary>
    private static void DrawFileRowActions (string file, string name) {
        if (ImGui.BeginDragDropSource()) {
            EditorUI.SetAssetDragPayload(file);
            ImGui.TextUnformatted(name);
            ImGui.EndDragDropSource();
        }

        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
            if (IsPrefabFile(file)) PrefabTab.OpenPreview(file);
            else if (IsSceneFile(file)) OpenScene(file);
            else if (IsTextAsset(file)) TextEditorTab.OpenFile(file);
        }

        EditorUI.PushPopupStyle();
        /// Search results are real files, so their context menu stays available — only the
        /// folder-creation entries of the pane background depend on an exact folder.
        if (ImGui.BeginPopupContextItem($"##FileContext_{file}")) {
            EditorUI.AutoClosePopup();
            if (IsPrefabFile(file) && ImGui.MenuItem("Open in Prefab Viewer")) {
                PrefabTab.OpenPreview(file);
                ImGui.CloseCurrentPopup();
            }
            else if (IsSceneFile(file) && ImGui.MenuItem("Open")) {
                OpenScene(file);
                ImGui.CloseCurrentPopup();
            }
            if (IsTextAsset(file) && ImGui.MenuItem("Edit as Text")) {
                TextEditorTab.OpenFile(file);
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.MenuItem("Reveal in Explorer")) {
                RevealInWindowsExplorer(file);
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.MenuItem("Show in Project Explorer")) {
                RevealFolderOf(file);
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.MenuItem("Rename")) {
                QueueRename(file);
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.MenuItem("Delete", "Del")) {
                QueueDelete(file);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();
    }

    /// <summary>Jumps the tree/files pane to a file's folder and selects the file.</summary>
    private static void RevealFolderOf (string file) {        if (!File.Exists(file) && !Directory.Exists(file)) return;
        /// Same path as an external reveal: the pending step expands every ancestor folder
        /// and scrolls both panes. Duplicating the jump here left the tree folded up, so a
        /// file revealed from a search result appeared with no context around it.
        _pendingReveal = Path.GetFullPath(file);
        _focusFrames = 6;
    }

    /// <summary>Opens the OS file browser with the asset selected. The menu entry used to
    /// jump the in-editor tree, which is not what "Reveal in Explorer" means to anyone;
    /// the in-editor jump now lives under "Show in Project Explorer".</summary>
    private static void RevealInWindowsExplorer (string path) {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full)) return;
        try {
            using Process? _ = Process.Start(new ProcessStartInfo {
                FileName = "explorer.exe",
                /// A folder opens directly; a file gets its folder opened with the file
                /// highlighted — the explorer.exe /select contract.
                Arguments = Directory.Exists(full) ? $"\"{full}\"" : $"/select,\"{full}\"",
                UseShellExecute = true,
            });
        } catch (Exception e) {
            EditorToast.ShowWarning($"Couldn't open Explorer: {e.Message}");
        }
    }

    /// <summary>Tints a file row for a moment so a reveal is visible even when the selection
    /// already sits on it.</summary>
    private static void FlashReveal (string path) {
        _revealFlashPath = Path.GetFullPath(path);
        /// Long enough to survive the tab-switch animation and a glance away; the tint is
        /// subtle, so a longer flash never reads as a stuck selection.
        _revealFlashUntil = DateTime.UtcNow.AddSeconds(3.0);
    }

    private static bool IsFlashing (string path) {
        if (_revealFlashPath is null || DateTime.UtcNow > _revealFlashUntil) return false;
        try {
            return string.Equals(Path.GetFullPath(path), _revealFlashPath, StringComparison.OrdinalIgnoreCase);
        } catch (Exception) {
            return false;
        }
    }

    /// <summary>Selected-row colours while a reveal flash is active (distinct from selection).</summary>
    private static void PushFlashColors () {
        ImGui.PushStyleColor(ImGuiCol.Header, RevealFlashColor);
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, RevealFlashColor * new Vector4(1f, 1f, 1f, 1.15f));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, RevealFlashColor);
    }

    /// <summary>Global results for the search box: every matching file under the whole src tree.</summary>
    private bool DrawSearchResults () {
        RefreshSearchResults();

        bool any = false;
        foreach (string file in _searchResults) {
            string display = DisplayPathOf(file);
            bool selected = string.Equals(_selectedFile, file, StringComparison.OrdinalIgnoreCase);

            ImGui.PushID(file);
            if (DrawAssetListRow(file, display, selected)) OnFileSelected(file);
            if (selected && _scrollToSelection) {
                ImGui.SetScrollHereY();
                _scrollToSelection = false;
            }
            DrawFileRowActions(file, Path.GetFileName(file));
            ImGui.PopID();

            any = true;
        }
        return any;
    }

    /// <summary>Cached recursive results; rebuilt only when the query text changes.</summary>
    private static readonly List<string> _searchResults = new();
    private static string? _searchResultsFor;
    private const int maxSearchResults = 500;

    private static void RefreshSearchResults () {
        if (string.Equals(_searchResultsFor, _search, StringComparison.Ordinal)) return;
        _searchResultsFor = _search;
        _searchResults.Clear();
        if (_search.Length == 0) return;

        /// Stack walk instead of SearchOption.AllDirectories: it can skip bin/obj and a
        /// single unreadable folder does not abort the whole search.
        Stack<string> pending = new Stack<string>();
        foreach (AssetRoot root in AssetRoots.All) pending.Push(root.Path);
        while (0 < pending.Count && _searchResults.Count < maxSearchResults) {
            string directory = pending.Pop();
            try {
                foreach (string sub in Directory.GetDirectories(directory))
                    if (!IsHiddenDirectory(Path.GetFileName(sub))) pending.Push(sub);

                foreach (string file in Directory.GetFiles(directory)) {
                    if (MatchesSearch(DisplayPathOf(file))) _searchResults.Add(file);
                    if (maxSearchResults <= _searchResults.Count) break;
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                /// Skip the unreadable folder; the rest of the tree still searches.
            }
        }
        _searchResults.Sort(StringComparer.OrdinalIgnoreCase);
    }

    private static bool MatchesSearch (string text) =>
        _search.Length == 0 || text.Contains(_search, StringComparison.OrdinalIgnoreCase);

    /// <summary>Path relative to the asset root with forward slashes — the search row label.</summary>
    private static string DisplayPathOf (string file) => GetDisplayPath(file).TrimStart('/');

    /// <summary>
    /// Breadcrumbs and the search box share one row. The box is small and right-aligned;
    /// it only drops to its own line when long crumbs leave no room for it.
    /// </summary>
    private static void DrawPathAndSearchBar () {
        string display = GetDisplayPath(_selectedFolder);

        Vector2 rowStart = ImGui.GetCursorPos();
        float rowWidth = ImGui.GetContentRegionAvail().X;
        float searchWidth = MathF.Min(140f, MathF.Max(80f, rowWidth*0.3f));
        /// Every control in this row is frame height, including the crumb labels: SmallButton
        /// and plain text sat on different baselines from the search box, which is what made
        /// the row look uneven.
        float rowHeight = ImGui.GetFrameHeight();

        /// Folders outside any asset root (e.g. a separate scenes folder) have no tree path — don't invent segments
        if (AssetRoots.Containing(_selectedFolder) is not null) DrawCrumbs(display, rowHeight);
        else {
            ImGui.SetCursorPosY(rowStart.Y + (rowHeight - ImGui.GetTextLineHeight())*0.5f);
            ImGui.TextDisabled(display);
        }

        float crumbsEnd = ImGui.GetItemRectMax().X;
        bool sameLine = rowStart.X + rowWidth - (crumbsEnd + 8f) >= searchWidth;
        ImGui.SetCursorPosY(rowStart.Y);
        if (sameLine) ImGui.SameLine(0f, 8f);
        ImGui.SetCursorPosX(rowStart.X + rowWidth - searchWidth);

        /// View switch sits just left of the search box so the right block stays aligned.
        /// Position it from the measured widths: the old fixed -74f offset assumed a narrower
        /// font and let "Grid" slide underneath the search field.
        float framePaddingX = ImGui.GetStyle().FramePadding.X;
        float itemSpacingX = ImGui.GetStyle().ItemSpacing.X;
        float viewSwitchWidth = ImGui.CalcTextSize("List").X + ImGui.CalcTextSize("Grid").X
            + framePaddingX*4f + itemSpacingX + 8f;
        ImGui.SetCursorPosX(rowStart.X + rowWidth - searchWidth - viewSwitchWidth);
        /// The active layout is highlighted, so the two buttons read as a segmented switch.
        Vector4 transparent = new(0f, 0f, 0f, 0f);
        Vector2 switchSize = new(0f, rowHeight);
        ImGui.PushStyleColor(ImGuiCol.Button, _gridView ? transparent : EditorUIStyle.AccentColor * new Vector4(1f, 1f, 1f, 0.35f));
        if (ImGui.Button("List##ExplorerViewList", switchSize)) _gridView = false;
        ImGui.PopStyleColor();
        ImGui.SameLine(0f, itemSpacingX);
        ImGui.PushStyleColor(ImGuiCol.Button, _gridView ? EditorUIStyle.AccentColor * new Vector4(1f, 1f, 1f, 0.35f) : transparent);
        if (ImGui.Button("Grid##ExplorerViewGrid", switchSize)) _gridView = true;
        ImGui.PopStyleColor();

        ImGui.SameLine(0f, 4f);
        ImGui.SetCursorPosX(rowStart.X + rowWidth - searchWidth);
        ImGui.SetNextItemWidth(searchWidth);
        ImGui.InputTextWithHint("##ExplorerSearch", "Search...", ref _search, 128);
    }

    /// <summary>Clickable path: each segment jumps to that folder. "/" is the asset root.
    /// Segments are frame-height flat buttons so the whole toolbar row shares one baseline
    /// and one margin.</summary>
    private static void DrawCrumbs (string display, float rowHeight) {
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, EditorUIStyle.AccentColor * new Vector4(1f, 1f, 1f, 0.24f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, EditorUIStyle.AccentColor * new Vector4(1f, 1f, 1f, 0.40f));
        ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.MutedTextColor);
        Vector2 crumbSize = new(0f, rowHeight);

        /// Project roots show their project name ("Engine:/Shaders"), the game root "/".
        AssetRoot root = AssetRoots.Containing(_selectedFolder) ?? AssetRoots.All[0];
        string rootLabel = AssetRoots.IsGameRoot(root) ? "/" : root.Name;
        if (ImGui.Button($"{rootLabel}##ExplorerCrumbRoot", crumbSize))
            SelectFolder(root.Path);
        DrawCrumbContext("##ExplorerCrumbContextRoot", root.Path);

        string relative = GetDisplayPath(_selectedFolder).TrimStart('/');
        if (relative.Contains(":/")) relative = relative[(relative.IndexOf(":/", StringComparison.Ordinal) + 1)..].TrimStart('/');
        string path = root.Path;
        string[] parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++) {
            path = Path.Combine(path, parts[i]);
            string segment = path;

            ImGui.SameLine(0f, 4f);
            /// The separator uses the same padded button so both sides of it line up.
            ImGui.Button($"/##ExplorerCrumbSep{i}", crumbSize);
            ImGui.SameLine(0f, 4f);

            /// The current folder is already selected, so its segment is just a label.
            if (i == parts.Length - 1) ImGui.Button($"{parts[i]}##ExplorerCrumbCurrent", crumbSize);
            else if (ImGui.Button($"{parts[i]}##ExplorerCrumb{i}", crumbSize)) SelectFolder(segment);
            DrawCrumbContext($"##ExplorerCrumbContext{i}", segment);
        }

        ImGui.PopStyleColor(4);
    }

    /// <summary>
    /// Context menu for a breadcrumb segment. The row is made of buttons, and a button
    /// swallows the right-click, so the pane's empty-space menu never opened here — one of
    /// the toolbar corners where right-click used to do nothing.
    /// </summary>
    private static void DrawCrumbContext (string id, string folder) {
        if (!Directory.Exists(folder)) return;
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextItem(id)) {
            EditorUI.AutoClosePopup();
            if (!string.Equals(_selectedFolder, folder, StringComparison.OrdinalIgnoreCase)
                && ImGui.MenuItem("Open Folder")) {
                SelectFolder(folder);
                ImGui.CloseCurrentPopup();
            }
            if (AssetRoots.IsReadOnly(folder)) {
                if (ImGui.MenuItem("Read-only repository — creation is disabled", "", false, false)) { }
            } else {
                DrawCreateContext(folder);
            }
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();
    }

    private static void SelectFolder (string path) {
        _selectedFolder = path;
        _selectedFile = null;
        /// Moving through the tree starts a folder view: a leftover global search would hide
        /// the folder the user just navigated to.
        _search = string.Empty;
        _searchResultsFor = null;
        EditorUI.SelectAsset(null);
    }

    /// <summary>Asset-root-relative path with forward slashes. The game root renders as
    /// "/Materials/...", repository roots as "Engine:/Shaders/...".</summary>
    internal static string GetDisplayPath (string path) {
        AssetRoot? root = AssetRoots.Containing(path);
        if (root is null) return path.Replace('\\', '/');

        string rootPath = Path.GetFullPath(root.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(full, rootPath, StringComparison.OrdinalIgnoreCase)) return "/";
        string relative = full[rootPath.Length..].Replace('\\', '/').TrimStart('/');
        return AssetRoots.IsGameRoot(root) ? "/" + relative : $"{root.Name}:/{relative}";
    }

    /// <summary>Selects and expands the given asset path in the Explorer.</summary>
    public static void RevealAsset (string path) {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (path.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)) {
            EditorToast.ShowWarning("Built-in asset — there is no file to reveal.");
            return;
        }

        /// Normalise to a full path with platform separators. Asset references carry
        /// forward slashes ("src/Materials/Bush.mat"); Path.Combine keeps them, so an
        /// un-normalised reveal path never string-matched the backslash paths that
        /// Directory.GetFiles returns — the file was selected internally but no row ever
        /// drew as selected, which looked like the reveal did nothing.
        string fullPath = Path.GetFullPath(Dirs.ResolveAssetPath(path));
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) {
            EditorToast.ShowWarning($"Can't reveal '{path}': the file does not exist.");
            return;
        }

        _pendingReveal = fullPath;
        _focusFrames = 6;
        EditorTabs.Open("Explorer");
    }

    private static void ApplyPendingReveal () {
        if (_pendingReveal is null) return;

        string path = Path.GetFullPath(_pendingReveal);
        _pendingReveal = null;

        if (!File.Exists(path) && !Directory.Exists(path)) return;

        /// A reveal must show the folder view: with a search active the pane draws global
        /// results instead, so the selected file never appeared and the reveal looked dead.
        _search = string.Empty;
        _searchResultsFor = null;

        _forceOpen.Clear();
        string? folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (folder is not null) {
            _selectedFolder = folder;
            for (string? dir = folder; dir is not null; dir = Path.GetDirectoryName(dir)) {
                _forceOpen.Add(dir);
                string full = Path.GetFullPath(dir);
                if (AssetRoots.All.Any(root => string.Equals(Path.GetFullPath(root.Path), full, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(full, Path.GetFullPath(Dirs.Scenes), StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }

        _selectedFile = path;
        _scrollToSelection = true;
        _scrollTreeToSelection = true;
        FlashReveal(path);
    }

    private static void QueueDelete (string path) {
        if (AssetRoots.IsReadOnly(path)) {
            EditorToast.ShowWarning($"{AssetRoots.Containing(path)?.Name ?? "Repository"} assets are read-only.");
            return;
        }
        _deletePath = Path.GetFullPath(path);
        _deleteReferences = CountReferences(_deletePath);
        _deletePopupRequested = true;
    }

    /// <summary>
    /// How many asset files on disk mention this file's project path. Scenes, prefabs and
    /// materials store references as strings, so deleting a referenced file leaves the
    /// reference dangling — the count is shown in the confirmation instead.
    /// </summary>
    private static int CountReferences (string fullPath) {
        string relative = GetAssetPathOf(fullPath);
        if (relative.Length == 0) return 0;
        int count = 0;
        try {
            foreach (string file in Directory.EnumerateFiles(Dirs.AssetsPath, "*.*", SearchOption.AllDirectories)) {
                string extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension is not (".json" or ".mat" or ".prefab" or ".shader")) continue;
                if (string.Equals(Path.GetFullPath(file), fullPath, StringComparison.OrdinalIgnoreCase)) continue;
                try {
                    if (File.ReadAllText(file).Contains(relative, StringComparison.OrdinalIgnoreCase)) count++;
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    /// An unreadable file simply doesn't count.
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
        }
        return count;
    }

    /// <summary>Project-relative asset path ("src/...") for a file inside the asset root.</summary>
    private static string GetAssetPathOf (string fullPath) {
        string root = Path.GetFullPath(Dirs.AssetsPath).TrimEnd(Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(fullPath);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return string.Empty;
        return "src/" + full[(root.Length + 1)..].Replace('\\', '/');
    }

    private static void ExecuteDelete () {
        if (_deletePath is null) return;
        string path = _deletePath;
        try {
            File.Delete(path);
            Log.log($"Deleted: {GetDisplayPath(path)}");
            if (string.Equals(_selectedFile, path, StringComparison.OrdinalIgnoreCase))
                _selectedFile = null;
            EditorUI.SelectAsset(null);
            if (_previews.Remove(path, out Preview preview))
                Engine.Graphics.Renderer.GL.DeleteTexture(preview.Handle);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.log($"Could not delete '{path}': {ex.Message}", LogType.warning);
        }
        _deletePath = null;
    }

    private static void QueueCreate (string directory, CreateKind kind, string name, string extension,
        string? source = null, PrimitiveTypes primitive = default) {
        if (AssetRoots.IsReadOnly(directory)) {
            EditorToast.ShowWarning($"{AssetRoots.Containing(directory)?.Name ?? "Repository"} assets are read-only.");
            return;
        }
        _createDirectory = directory;
        _createKind = kind;
        _createName = name;
        _createExtension = extension;
        _createSource = source;
        _createPrimitive = primitive;
        _createPopupRequested = true;
    }

    private static void QueueCreateFirstMatching (string directory, CreateKind kind, string name,
        string extension, string sourceDirectory) {
        string? source = Directory.Exists(sourceDirectory)
            ? Directory.GetFiles(sourceDirectory, "*" + extension, SearchOption.AllDirectories).FirstOrDefault()
            : null;
        QueueCreate(directory, kind, name, extension, source);
    }

    private static void DrawPendingPopups () {
        if (_createPopupRequested) {
            ImGui.OpenPopup("ExplorerCreateAsset");
            _createPopupRequested = false;
        }
        bool createOpen = true;
        if (ImGui.BeginPopupModal("ExplorerCreateAsset", ref createOpen, ImGuiWindowFlags.AlwaysAutoResize)) {
            ImGui.TextUnformatted("Asset name");
            ImGui.SetNextItemWidth(320f);
            bool submitted = ImGui.InputText("##AssetName", ref _createName, 256,
                ImGuiInputTextFlags.EnterReturnsTrue);
            if (submitted || ImGui.Button("Create")) {
                ExecuteCreate();
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape)) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        if (_renamePopupRequested) {
            ImGui.OpenPopup("ExplorerRename");
            _renamePopupRequested = false;
        }
        bool renameOpen = true;
        if (ImGui.BeginPopupModal("ExplorerRename", ref renameOpen, ImGuiWindowFlags.AlwaysAutoResize)) {
            ImGui.TextUnformatted("New name");
            ImGui.SetNextItemWidth(320f);
            bool submitted = ImGui.InputText("##RenameName", ref _renameName, 256,
                ImGuiInputTextFlags.EnterReturnsTrue);
            if (submitted || ImGui.Button("Rename")) {
                ExecuteRename();
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape)) {
                _renamePath = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        if (_deletePopupRequested) {
            ImGui.OpenPopup("ExplorerDelete");
            _deletePopupRequested = false;
        }
        bool deleteOpen = true;
        if (_deletePath is not null
            && ImGui.BeginPopupModal("ExplorerDelete", ref deleteOpen, ImGuiWindowFlags.AlwaysAutoResize)) {
            ImGui.TextUnformatted($"Delete \"{Path.GetFileName(_deletePath)}\"?");
            if (0 < _deleteReferences)
                ImGui.TextDisabled($"Referenced by {_deleteReferences} asset file(s) — those references dangle until reassigned.");
            else
                ImGui.TextDisabled("Nothing on disk references it.");
            ImGui.TextDisabled("An instance already loaded in this session keeps working until the asset reloads.");
            ImGui.Separator();
            if (ImGui.Button("Delete") || ImGui.IsKeyPressed(ImGuiKey.Enter)) {
                ExecuteDelete();
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape)) {
                _deletePath = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
    }

    private static void ExecuteCreate () {
        string name = _createName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        switch (_createKind) {
            case CreateKind.Scene:
                Engine.Scene.Create(GetUniquePath(_createDirectory, name, ".json"));
                break;
            case CreateKind.Prefab:
                CreatePrefabAsset(_createDirectory, name);
                break;
            case CreateKind.Material:
                CreateMaterial(_createDirectory, name, AssetsEngine._mat_Lit);
                break;
            case CreateKind.MaterialUnlit:
                CreateMaterial(_createDirectory, name, AssetsEngine._mat_Unlit);
                break;
            case CreateKind.MaterialTransparent:
                CreateMaterial(_createDirectory, name, AssetsEngine._mat_UnlitTransparent);
                break;
            case CreateKind.MaterialSkybox:
                CreateSkyboxMaterial(_createDirectory, name);
                break;
            case CreateKind.MaterialSkyboxProcedural:
                CreateSkyboxMaterialFromShader(_createDirectory, name,
                    Path.Combine(Dirs.AssetsPath, "Shaders", "SkyboxProcedural.shader"));
                break;
            case CreateKind.MaterialSkyboxClouds:
                CreateSkyboxMaterialFromShader(_createDirectory, name,
                    Path.Combine(Dirs.AssetsPath, "Shaders", "SkyboxClouds.shader"));
                break;
            case CreateKind.Shader:
                CreateShader(_createDirectory, name, AssetsEngine._sh_Lit_Instanced);
                break;
            case CreateKind.ShaderUnlit:
                CreateShader(_createDirectory, name, AssetsEngine._sh_Unlit);
                break;
            case CreateKind.ShaderTransparent:
                CreateShader(_createDirectory, name, AssetsEngine._sh_UnlitTransparent);
                break;
            case CreateKind.ShaderSkybox:
                CreateShader(_createDirectory, name, AssetsEngine._sh_Skybox);
                break;
            case CreateKind.Texture or CreateKind.HdrTexture or CreateKind.Font or CreateKind.Audio:
                if (_createSource is not null)
                    CreateCopiedAsset(_createDirectory, name, _createExtension, _createSource);
                break;
            case CreateKind.Folder:
                Directory.CreateDirectory(GetUniquePath(_createDirectory, name, string.Empty));
                break;
            case CreateKind.Mesh:
                CreateMesh(_createDirectory, _createPrimitive, name);
                break;
        }
    }

    private static void QueueRename (string path) {
        if (AssetRoots.IsReadOnly(path)) {
            EditorToast.ShowWarning($"{AssetRoots.Containing(path)?.Name ?? "Repository"} assets are read-only.");
            return;
        }
        _renamePath = path;
        _renameName = Path.GetFileName(path);
        _renamePopupRequested = true;
    }

    private static void ExecuteRename () {
        if (_renamePath is null) return;
        string name = _renameName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        string? parent = Path.GetDirectoryName(_renamePath);
        if (string.IsNullOrEmpty(parent)) return;
        string target = Path.Combine(parent, name);
        if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(_renamePath), StringComparison.OrdinalIgnoreCase)
            && (File.Exists(target) || Directory.Exists(target))) return;
        try {
            if (Directory.Exists(_renamePath)) Directory.Move(_renamePath, target);
            else if (File.Exists(_renamePath)) File.Move(_renamePath, target);
        } catch (Exception ex) {
            Log.log($"Could not rename '{_renamePath}': {ex.Message}", LogType.warning);
            return;
        }
        _renamePath = null;
    }

    static void DrawCreateContext (string directory) {
        if (ImGui.BeginMenu("Create")) {
            if (ImGui.MenuItem("Scene")) QueueCreate(directory, CreateKind.Scene, "New Scene", ".json");
            if (ImGui.MenuItem("Prefab")) QueueCreate(directory, CreateKind.Prefab, "New Prefab", ".prefab.json");

            if (ImGui.BeginMenu("Material")) {
                if (ImGui.MenuItem("Lit")) QueueCreate(directory, CreateKind.Material, "New Material", ".mat");
                if (ImGui.MenuItem("Unlit")) QueueCreate(directory, CreateKind.MaterialUnlit, "New Unlit Material", ".mat");
                if (ImGui.MenuItem("Transparent")) QueueCreate(directory, CreateKind.MaterialTransparent, "New Transparent Material", ".mat");
                if (ImGui.MenuItem("Skybox")) QueueCreate(directory, CreateKind.MaterialSkybox, "New Skybox Material", ".mat");
                if (ImGui.MenuItem("Skybox Procedural")) QueueCreate(directory, CreateKind.MaterialSkyboxProcedural, "New Procedural Skybox", ".mat");
                if (ImGui.MenuItem("Skybox Clouds")) QueueCreate(directory, CreateKind.MaterialSkyboxClouds, "New Cloud Skybox", ".mat");
                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu("Shader")) {
                if (ImGui.MenuItem("Lit")) QueueCreate(directory, CreateKind.Shader, "New Shader", ".shader");
                if (ImGui.MenuItem("Unlit")) QueueCreate(directory, CreateKind.ShaderUnlit, "New Unlit Shader", ".shader");
                if (ImGui.MenuItem("Transparent")) QueueCreate(directory, CreateKind.ShaderTransparent, "New Transparent Shader", ".shader");
                if (ImGui.MenuItem("Skybox")) QueueCreate(directory, CreateKind.ShaderSkybox, "New Skybox Shader", ".shader");
                ImGui.EndMenu();
            }

            if (ImGui.MenuItem("Texture")) QueueCreate(directory, CreateKind.Texture, "New Texture", ".png",
                Path.Combine(Dirs.Textures, "white.png"));
            if (ImGui.MenuItem("HDR Texture")) QueueCreateFirstMatching(directory, CreateKind.HdrTexture, "New HDR Texture", ".hdr",
                Dirs.Textures);
            if (ImGui.MenuItem("Font")) QueueCreateFirstMatching(directory, CreateKind.Font, "New Font", ".ttf",
                Dirs.Fonts);
            if (ImGui.MenuItem("Audio Clip")) QueueCreateFirstMatching(directory, CreateKind.Audio, "New Audio", ".wav",
                Path.Combine(Dirs.AssetsPath, "Sounds"));

            /// Scripts are created by the script wizard, which already asks for a name
            if (ImGui.MenuItem("Script")) {
                ScriptCreator.Request();
                ImGui.CloseCurrentPopup();
            }

            if (ImGui.MenuItem("Folder")) QueueCreate(directory, CreateKind.Folder, "New Folder", string.Empty);

            if (ImGui.BeginMenu("Mesh")) {
                foreach (PrimitiveTypes primitive in Enum.GetValues<PrimitiveTypes>()) {
                    if (!IsMeshPrimitive(primitive)) continue;
                    if (ImGui.MenuItem(primitive.ToString()))
                        QueueCreate(directory, CreateKind.Mesh, primitive.ToString(), ".fbx", primitive: primitive);
                }
                ImGui.EndMenu();
            }
            ImGui.EndMenu();
        }
    }

    private static void DrawFolderDropTarget (string directory) {
        if (!ImGui.BeginDragDropTarget()) return;
        GameObject? dragged = EditorUI.AcceptGameObjectDragPayload();
        if (dragged is not null) CreatePrefabFromSceneObject(directory, dragged);
        ImGui.EndDragDropTarget();
    }

    private static bool IsMeshPrimitive (PrimitiveTypes primitive) => primitive switch {
        PrimitiveTypes.Cube or PrimitiveTypes.Sphere or PrimitiveTypes.Capsule
            or PrimitiveTypes.Plane or PrimitiveTypes.Cylinder or PrimitiveTypes.Cone
            or PrimitiveTypes.Torus or PrimitiveTypes.Suzanne => true,
        _ => false,
    };

    private static void CreatePrefabAsset (string directory, string name) {
        GameObject go = new GameObject { Name = name };
        try {
            string path = GetUniquePath(directory, name, ".prefab.json");
            go.Save(path);
        } finally {
            // GameObject's public constructor registers with the active scene. An
            // Explorer-created empty prefab must not leave an extra scene object.
            go.DestroyImmediate();
        }
    }

    private static void CreatePrefabFromSceneObject (string directory, GameObject source) {
        string path = GetUniquePath(directory, source.Name, ".prefab.json");
        string? previousPath = source.Path;
        source.Save(path);
        source.Path = previousPath;
        Log.log($"Prefab created: {path}");
    }

    private static void CreateMaterial (string directory, string name, Material template) {
        string path = GetUniquePath(directory, name, ".mat");
        Material material = template.Clone();
        material.Name = Path.GetFileNameWithoutExtension(path);
        material.Save(path);
    }

    /// <summary>
    /// Skybox materials run a custom ApplyCustom pass, so Clone() (which only copies
    /// base Material state) would produce a plain lit material. Build the right type.
    /// </summary>
    private static void CreateSkyboxMaterial (string directory, string name) {
        CreateSkyboxMaterialFromShader(directory, name, null);
    }

    /// <summary>Creates a skybox material for a fullscreen sky shader (null = the built-in
    /// equirect Skybox shader). Procedural and cloud skies become plain .mat assets that the
    /// Inspector can edit: every uniform the shader declares is filled with its default.</summary>
    private static void CreateSkyboxMaterialFromShader (string directory, string name, string? shaderPath) {
        string path = GetUniquePath(directory, name, ".mat");
        Shader? shader = null;
        if (shaderPath is not null) {
            try {
                shader = Assets.Load<Shader>(shaderPath);
            } catch (Exception ex) {
                Log.log($"Could not create skybox material: '{shaderPath}' failed to load: {ex.Message}", LogType.error);
                return;
            }
            if (shader is null) return;
        }
        new MaterialSkybox(shader ?? AssetsEngine._sh_Skybox) {
            Name = Path.GetFileNameWithoutExtension(path),
        }.Save(path);
    }

    private static void CreateShader (string directory, string name, Shader template) {        string path = GetUniquePath(directory, name, ".shader");
        Shader shader = template.Clone(Path.GetFileNameWithoutExtension(path));
        try {
            shader.Save(path);
        } finally {
            shader.Dispose();
        }
    }

    private static void CreateMesh (string directory, PrimitiveTypes primitive, string name) {
        string? source = primitive switch {
            PrimitiveTypes.Cube => Path.Combine(Dirs.Models, "Cube.fbx"),
            PrimitiveTypes.Sphere => Path.Combine(Dirs.Models, "Sphere.fbx"),
            PrimitiveTypes.Capsule => Path.Combine(Dirs.Models, "Capsule.fbx"),
            PrimitiveTypes.Plane => Path.Combine(Dirs.Models, "Plane.fbx"),
            PrimitiveTypes.Cylinder => Path.Combine(Dirs.Models, "Cylinder.fbx"),
            PrimitiveTypes.Cone => Path.Combine(Dirs.Models, "Cone.fbx"),
            PrimitiveTypes.Torus => Path.Combine(Dirs.Models, "Torus.fbx"),
            PrimitiveTypes.Suzanne => Path.Combine(Dirs.Models, "Suzanne.fbx"),
            _ => null,
        };
        if (source is null || !File.Exists(source)) return;
        string path = GetUniquePath(directory, name, ".fbx");
        File.Copy(source, path);
    }

    private static void CreateCopiedAsset (string directory, string name, string extension, string source) {
        if (!File.Exists(source)) return;
        string path = GetUniquePath(directory, name, extension);
        File.Copy(source, path);
    }

    private static void CreateFolder (string directory) {
        string path = GetUniquePath(directory, "New Folder", "");
        Directory.CreateDirectory(path);
    }

    private static string GetUniquePath (string directory, string name, string extension) {
        Dirs.EnsureExist(directory);
        string safeName = string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "New Asset";
        string path = Path.Combine(directory, safeName + extension);
        int suffix = 1;
        while (File.Exists(path) || Directory.Exists(path))
            path = Path.Combine(directory, $"{safeName} {suffix++}{extension}");
        return path;
    }

    static bool IsPrefabFile (string path) {
        return path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsSceneFile (string path) {
        return string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase) && !IsPrefabFile(path);
    }

    /// <summary>Assets a plain-text editor can open; scenes and prefabs are text too, but
    /// they double-click into their own viewers, so the text editor is the context action.</summary>
    internal static bool IsTextAsset (string path) {
        return Path.GetExtension(path).ToLowerInvariant() switch {
            ".shader" or ".glsl" or ".vert" or ".frag" or ".txt" or ".md" or ".ini"
                or ".json" or ".xml" or ".yml" or ".yaml" or ".cs" or ".csv" => true,
            _ => false,
        };
    }

    static void OpenScene (string path) {
        string fullPath = Path.GetFullPath(path);

        /// Opening a scene destroys the current one; route through the shared prompt
        /// so unsaved edits are not silently lost.
        EditorUI.RequestSceneChange(() => {
            try {
                /// Scene.Load already logs why a scene could not be read; returning null also
                /// covers a missing file.
                if (Engine.Scene.Load(fullPath) is null)
                    Log.log($"Could not open scene: {fullPath}", LogType.error);
                else
                    EditorStartupScene.Remember(fullPath);
            } catch (Exception exception) {
                // A malformed component or missing asset should be reported in the
                // editor instead of terminating the UI thread during a menu click.
                Log.log($"Failed to open scene '{fullPath}': {exception.Message}", LogType.error);
            }
        });
    }

    static void OnFileSelected (string path) {
        _selectedFile = path;
        /// The Inspector follows the asset selection, so picking a .mat in the Explorer
        /// shows its shader and uniforms without opening a preview.
        EditorUI.SelectAsset(path);
    }

    /// <summary>A downscaled thumbnail of an image asset, uploaded once and cached by path.</summary>
    private readonly record struct Preview (uint Handle, int Width, int Height);
    private static readonly Dictionary<string, Preview> _previews = new(StringComparer.OrdinalIgnoreCase);
    private const int maxPreviews = 96;

    private static bool IsPreviewableImage (string path) {
        return Path.GetExtension(path).ToLowerInvariant() switch {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" => true,
            _ => false,
        };
    }

    private static Preview? PreviewOf (string path) {
        if (!IsPreviewableImage(path)) return null;
        if (_previews.TryGetValue(path, out Preview cached)) return cached;

        Preview? loaded = LoadPreview(path);
        if (loaded is not null) {
            if (maxPreviews < _previews.Count) ClearPreviews();
            _previews[path] = loaded.Value;
        }
        return loaded;
    }

    private static void ClearPreviews () {
        Gfx gl = Engine.Graphics.Renderer.GL;
        foreach (Preview preview in _previews.Values) gl.DeleteTexture(preview.Handle);
        _previews.Clear();
    }

    /// <summary>
    /// Reads the image on disk and uploads a small box-filtered copy. Decoding through
    /// the full file keeps the CPU cost out of the frame path for later frames, and the
    /// 64px cap keeps a folder of 4K textures from eating VRAM for its thumbnails.
    /// </summary>
    private static unsafe Preview? LoadPreview (string path) {
        try {
            byte[] pixels;
            int width, height;
            using (FileStream stream = File.OpenRead(path)) {
                ImageResult image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
                width = image.Width;
                height = image.Height;
                pixels = image.Data;
            }
            if (width <= 0 || height <= 0 || pixels.Length < width*height*4) return null;

            const int target = 64;
            float scale = MathF.Min(1f, target/(float)Math.Max(width, height));
            int thumbWidth = Math.Max(1, (int)(width*scale));
            int thumbHeight = Math.Max(1, (int)(height*scale));
            byte[] thumb = new byte[thumbWidth*thumbHeight*4];

            /// Box filter: average the source rect behind each target pixel, so fine line
            /// art and alpha cut-outs stay readable at icon size instead of shimmering.
            for (int y = 0; y < thumbHeight; y++) {
                int sy0 = (int)(y/scale);
                int sy1 = Math.Min(height, Math.Max(sy0 + 1, (int)((y + 1)/scale)));
                for (int x = 0; x < thumbWidth; x++) {
                    int sx0 = (int)(x/scale);
                    int sx1 = Math.Min(width, Math.Max(sx0 + 1, (int)((x + 1)/scale)));
                    int r = 0, g = 0, b = 0, a = 0, n = 0;
                    for (int py = sy0; py < sy1; py++) {
                        int row = py*width;
                        for (int px = sx0; px < sx1; px++) {
                            int i = (row + px)*4;
                            r += pixels[i]; g += pixels[i + 1]; b += pixels[i + 2]; a += pixels[i + 3]; n++;
                        }
                    }
                    int d = (y*thumbWidth + x)*4;
                    thumb[d] = (byte)(r/n);
                    thumb[d + 1] = (byte)(g/n);
                    thumb[d + 2] = (byte)(b/n);
                    thumb[d + 3] = (byte)(a/n);
                }
            }

            Gfx gl = Engine.Graphics.Renderer.GL;
            uint handle = gl.GenTexture();
            gl.ActiveTexture(TextureUnit.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, handle);
            fixed (byte* data = thumb) {
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)thumbWidth, (uint)thumbHeight,
                    0, PixelFormat.Rgba, PixelType.UnsignedByte, data);
            }
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
            gl.BindTexture(TextureTarget.Texture2D, 0);
            return new Preview(handle, thumbWidth, thumbHeight);
        } catch (Exception) {
            /// Unreadable or unsupported image: fall back to the procedural type chip.
            return null;
        }
    }

}
