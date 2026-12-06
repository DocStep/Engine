using ImGuiNET;

using System.Linq;
using Engine.Graphics;

namespace Editor.Graphics;


public class ExplorerTab : IEditorTab {

    private enum CreateKind {
        Scene, Prefab,
        Material, MaterialUnlit, MaterialSkybox,
        Shader, ShaderUnlit, ShaderSkybox,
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
    private static readonly HashSet<string> _forceOpen = new(StringComparer.OrdinalIgnoreCase);
    private static string? _pendingReveal;
    private static bool _scrollToSelection;
    private static bool _focusRequested;

    public string Name { get; set; } = "Explorer";
    public bool isActive { get; set; } = true;
    //static readonly string RootPath = Path.GetFullPath("src");

    //static string pathSelected = string.Empty;


    public void Draw () {
        ImGui.Begin("Explorer", EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        if (_focusRequested) {
            ImGui.SetWindowFocus();
            _focusRequested = false;
        }

        if (string.IsNullOrEmpty(_selectedFolder) || !Directory.Exists(_selectedFolder))
            _selectedFolder = Dirs.AssetsPath;

        ApplyPendingReveal();

        Vector2 avail = ImGui.GetContentRegionAvail();
        float maxTreeWidth = MathF.Max(150f, avail.X - 120f);
        _treeWidth = Math.Clamp(_treeWidth, 80f, maxTreeWidth);

        /// Tighter gutters: tree rows need far less padding than the default window.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(5f, 4f));
        ImGui.PushStyleVar(ImGuiStyleVar.IndentSpacing, 9f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(3f, ImGui.GetStyle().FramePadding.Y));
        ImGui.BeginChild("##ExplorerTree", new Vector2(_treeWidth, avail.Y));
        DrawFolderTree();
        ImGui.EndChild();
        ImGui.PopStyleVar(3);

        ImGui.SameLine(0f, 2f);
        DrawSplitter(avail, maxTreeWidth);
        ImGui.SameLine(0f, 2f);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(5f, 4f));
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
        /// The asset root is the tree's implicit root — show the folders inside src directly
        bool any = false;
        foreach (string dir in Directory.GetDirectories(Dirs.AssetsPath)) {
            string name = Path.GetFileName(dir);
            if (IsHiddenDirectory(name)) continue;
            DrawFolderNode(dir, name);
            any = true;
        }
        if (!any) ImGui.TextDisabled("No folders");

        if (!string.Equals(Path.GetFullPath(Dirs.Scenes), Path.GetFullPath(Path.Combine(Dirs.AssetsPath, "Scenes")), StringComparison.OrdinalIgnoreCase))
            DrawFolderNode(Dirs.Scenes, "Project Scenes");

        /// Right-clicking the empty part of the tree creates into the selected folder,
        /// so assets can be made without first switching to the files pane.
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextWindow("##ExplorerTreeCreateContext",
                ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems)) {
            EditorUI.AutoClosePopup();
            DrawCreateContext(string.IsNullOrEmpty(_selectedFolder) ? Dirs.AssetsPath : _selectedFolder);
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();

        _forceOpen.Clear();
    }

    private void DrawFolderNode (string path, string label) {
        if (_forceOpen.Contains(path)) ImGui.SetNextItemOpen(true);

        /// Anything with contents can be unfolded — folders holding only files included.
        /// They used to be drawn as leaves, which left half of the tree without a triangle.
        bool hasEntries = HasVisibleEntries(path);
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (!hasEntries) flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;

        bool open = ImGui.TreeNodeEx(label, flags);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen()) SelectFolder(path);

        DrawFolderDropTarget(path);

        /// Creating assets is an empty-space gesture (at the selected folder); right-clicking
        /// a folder row only acts on that folder.
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextItem($"##FolderContext_{path}")) {
            EditorUI.AutoClosePopup();
            if (ImGui.MenuItem("Rename")) {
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
            /// Files unfold under their folder so the tree shows what a directory holds.
            foreach (string file in Directory.GetFiles(path))
                DrawFileLeaf(file);
            ImGui.TreePop();
        }
    }

    /// <summary>A file row inside the folder tree (mirrors the files pane's selection/open).</summary>
    private void DrawFileLeaf (string file) {
        string name = Path.GetFileName(file);
        bool selected = string.Equals(_selectedFile, file, StringComparison.OrdinalIgnoreCase);

        /// A leaf tree node reserves the arrow column, so file names line up with the
        /// sibling folder names. A plain Selectable sat one arrow-width to their left.
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen
            | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (selected) flags |= ImGuiTreeNodeFlags.Selected;
        ImGui.TreeNodeEx(name, flags);
        if (ImGui.IsItemClicked()) OnFileSelected(file);

        if (ImGui.BeginDragDropSource()) {
            EditorUI.SetAssetDragPayload(file);
            ImGui.TextUnformatted(name);
            ImGui.EndDragDropSource();
        }

        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
            if (IsPrefabFile(file)) PrefabTab.OpenPreview(file);
            else if (IsSceneFile(file)) OpenScene(file);
        }
    }

    private static bool IsHiddenDirectory (string name) {
        return string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasVisibleEntries (string path) {
        foreach (string dir in Directory.GetDirectories(path))
            if (!IsHiddenDirectory(Path.GetFileName(dir))) return true;
        return Directory.GetFiles(path).Length > 0;
    }

    private void DrawFilesPane () {
        if (!Directory.Exists(_selectedFolder)) {
            ImGui.TextDisabled("No folder selected");
            return;
        }

        DrawPathAndSearchBar();
        ImGui.Separator();

        bool any = _search.Length > 0 ? DrawSearchResults() : DrawFolderContents();
        if (!any) ImGui.TextDisabled(_search.Length == 0 ? "Empty folder" : "No matches");

        _scrollToSelection = false;

        Vector2 remaining = ImGui.GetContentRegionAvail();
        ImGui.InvisibleButton("##ExplorerFilesDrop", new Vector2(-1f, MathF.Max(4f, remaining.Y)));
        DrawFolderDropTarget(_selectedFolder);

        /// The drop zone covers every pixel below the files, which is the empty space of
        /// this pane. It must be the popup's owner: a window-level popup with
        /// NoOpenOverItems is suppressed over an item like this invisible button, so
        /// right-clicking the blank area used to do nothing. Creation always targets the
        /// folder shown in the path bar.
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextItem("##ExplorerCreateContext")) {
            EditorUI.AutoClosePopup();
            DrawCreateContext(_selectedFolder);
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();
    }

    /// <summary>The selected folder's subfolders and files.</summary>
    private bool DrawFolderContents () {
        bool any = false;
        foreach (string dir in Directory.GetDirectories(_selectedFolder)) {
            string name = Path.GetFileName(dir);
            any = true;
            bool selected = string.Equals(_selectedFile, dir, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable($"[{name}]", selected)) {
                _selectedFile = dir;
                _selectedFolder = dir;
            }
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
                _selectedFolder = dir;
                _selectedFile = null;
            }

            if (ImGui.BeginDragDropSource()) {
                EditorUI.SetAssetDragPayload(dir);
                ImGui.TextUnformatted(name);
                ImGui.EndDragDropSource();
            }

            EditorUI.PushPopupStyle();
            if (ImGui.BeginPopupContextItem($"##FileFolderContext_{dir}")) {
                EditorUI.AutoClosePopup();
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
            if (ImGui.Selectable(name, selected)) OnFileSelected(file);
            if (selected && _scrollToSelection) {
                ImGui.SetScrollHereY();
                _scrollToSelection = false;
            }
            DrawFileRowActions(file, name);
        }

        return any;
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
        }

        EditorUI.PushPopupStyle();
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
            if (ImGui.MenuItem("Reveal in Explorer")) {
                RevealFolderOf(file);
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.MenuItem("Rename")) {
                QueueRename(file);
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();
    }

    /// <summary>Jumps the tree/files pane to a file's folder and selects the file.</summary>
    private static void RevealFolderOf (string file) {
        string? folder = Path.GetDirectoryName(file);
        if (folder is null) return;

        _search = string.Empty;
        _searchResultsFor = null;
        SelectFolder(folder);
        _selectedFile = file;
        _scrollToSelection = true;
    }

    /// <summary>Global results for the search box: every matching file under the whole src tree.</summary>
    private bool DrawSearchResults () {
        RefreshSearchResults();

        bool any = false;
        foreach (string file in _searchResults) {
            string display = DisplayPathOf(file);
            bool selected = string.Equals(_selectedFile, file, StringComparison.OrdinalIgnoreCase);

            ImGui.PushID(file);
            if (ImGui.Selectable(display, selected)) OnFileSelected(file);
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
        pending.Push(Dirs.AssetsPath);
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

        /// Folders outside src (e.g. a separate scenes folder) have no tree path — don't invent segments
        if (display.StartsWith('/')) DrawCrumbs(display);
        else ImGui.TextDisabled(display);

        float crumbsEnd = ImGui.GetItemRectMax().X;
        bool sameLine = rowStart.X + rowWidth - (crumbsEnd + 8f) >= searchWidth;
        if (sameLine) ImGui.SameLine(0f, 8f);
        ImGui.SetCursorPosX(rowStart.X + rowWidth - searchWidth);

        ImGui.SetNextItemWidth(searchWidth);
        ImGui.InputTextWithHint("##ExplorerSearch", "Search...", ref _search, 128);
    }

    /// <summary>Clickable path: each segment jumps to that folder. "/" is the asset root.</summary>
    private static void DrawCrumbs (string display) {
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0f, 0f, 0f, 0f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, EditorUIStyle.AccentColor * new Vector4(1f, 1f, 1f, 0.24f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, EditorUIStyle.AccentColor * new Vector4(1f, 1f, 1f, 0.40f));
        ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.MutedTextColor);

        if (ImGui.SmallButton("/##ExplorerCrumbRoot"))
            SelectFolder(Dirs.AssetsPath);

        string relative = display.TrimStart('/');
        string path = Dirs.AssetsPath;
        string[] parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++) {
            path = Path.Combine(path, parts[i]);

            ImGui.SameLine(0f, 4f);
            ImGui.TextDisabled("/");
            ImGui.SameLine(0f, 4f);

            /// The current folder is already selected, so its segment is just a label
            if (i == parts.Length - 1) ImGui.TextUnformatted(parts[i]);
            else if (ImGui.SmallButton($"{parts[i]}##ExplorerCrumb{i}")) SelectFolder(path);
        }

        ImGui.PopStyleColor(4);
    }

    private static void SelectFolder (string path) {
        _selectedFolder = path;
        _selectedFile = null;
    }

    /// <summary>Asset-tree path without the project's src/ prefix; "/" is the tree root.</summary>
    internal static string GetDisplayPath (string path) {
        string root = Dirs.AssetsPath;
        if (string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return "/";
        if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return "/" + path[root.Length..].Replace('\\', '/').TrimStart('/');
        return path.Replace('\\', '/');
    }

    /// <summary>Selects and expands the given asset path in the Explorer.</summary>
    public static void RevealAsset (string path) {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (path.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)) return;

        string fullPath = Dirs.ResolveAssetPath(path);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) return;

        _pendingReveal = fullPath;
        _focusRequested = true;
        EditorTabs.Open("Explorer");
    }

    private static void ApplyPendingReveal () {
        if (_pendingReveal is null) return;

        string path = _pendingReveal;
        _pendingReveal = null;

        if (!File.Exists(path) && !Directory.Exists(path)) return;

        _forceOpen.Clear();
        string? folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (folder is not null) {
            _selectedFolder = folder;
            for (string? dir = folder; dir is not null; dir = Path.GetDirectoryName(dir)) {
                _forceOpen.Add(dir);
                if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(Dirs.AssetsPath), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFullPath(dir), Path.GetFullPath(Dirs.Scenes), StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }

        _selectedFile = path;
        _scrollToSelection = true;
    }

    private static void QueueCreate (string directory, CreateKind kind, string name, string extension,
        string? source = null, PrimitiveTypes primitive = default) {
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
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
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
            if (ImGui.Button("Cancel")) {
                _renamePath = null;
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
            case CreateKind.MaterialSkybox:
                CreateSkyboxMaterial(_createDirectory, name);
                break;
            case CreateKind.Shader:
                CreateShader(_createDirectory, name, AssetsEngine._sh_Lit_Instanced);
                break;
            case CreateKind.ShaderUnlit:
                CreateShader(_createDirectory, name, AssetsEngine._sh_Unlit);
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
                if (ImGui.MenuItem("Skybox")) QueueCreate(directory, CreateKind.MaterialSkybox, "New Skybox Material", ".mat");
                ImGui.EndMenu();
            }

            if (ImGui.BeginMenu("Shader")) {
                if (ImGui.MenuItem("Lit")) QueueCreate(directory, CreateKind.Shader, "New Shader", ".shader");
                if (ImGui.MenuItem("Unlit")) QueueCreate(directory, CreateKind.ShaderUnlit, "New Unlit Shader", ".shader");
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
        string path = GetUniquePath(directory, name, ".mat");
        new MaterialSkybox(AssetsEngine._sh_Skybox) {
            Name = Path.GetFileNameWithoutExtension(path),
        }.Save(path);
    }

    private static void CreateShader (string directory, string name, Shader template) {
        string path = GetUniquePath(directory, name, ".shader");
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

    void OnFileSelected (string path) {
        _selectedFile = path;
    }

}
