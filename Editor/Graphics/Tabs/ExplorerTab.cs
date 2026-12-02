using ImGuiNET;

using System.Linq;
using Engine.Graphics;

namespace Editor.Graphics;


public class ExplorerTab : IEditorTab {

    private enum CreateKind { Scene, Prefab, Material, Shader, Texture, HdrTexture, Font, Audio, Folder, Mesh }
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
    private static bool _scriptPopupRequested;
    private static string _scriptName = "NewScript";

    /// <summary>Left folder tree width, dragged with the splitter.</summary>
    private static float _treeWidth = 200f;
    private static string _selectedFolder = string.Empty;
    private static string? _selectedFile;
    private static readonly HashSet<string> _forceOpen = new(StringComparer.OrdinalIgnoreCase);
    private static string? _pendingReveal;
    private static bool _scrollToSelection;
    private static bool _focusRequested;

    public string Name { get; set; } = "Explorer";
    public bool isActive { get; set; } = true;
    //static readonly string RootPath = Path.GetFullPath("src");

    //static string pathSelected = string.Empty;


    public void Draw () {
        ImGui.Begin("Explorer");

        EditorUI.DrawTabContext(this);

        if (_focusRequested) {
            ImGui.SetWindowFocus();
            _focusRequested = false;
        }

        if (string.IsNullOrEmpty(_selectedFolder) || !Directory.Exists(_selectedFolder))
            _selectedFolder = Dirs.AssetsPath;

        ApplyPendingReveal();
        DrawToolbar();

        Vector2 avail = ImGui.GetContentRegionAvail();
        float maxTreeWidth = MathF.Max(80f, avail.X - 120f);
        _treeWidth = Math.Clamp(_treeWidth, 80f, maxTreeWidth);

        ImGui.BeginChild("##ExplorerTree", new Vector2(_treeWidth, avail.Y), ImGuiChildFlags.Border);
        DrawFolderTree();
        ImGui.EndChild();

        ImGui.SameLine(0f, 2f);
        DrawSplitter(avail, maxTreeWidth);
        ImGui.SameLine(0f, 2f);

        ImGui.BeginChild("##ExplorerFiles", new Vector2(0f, avail.Y), ImGuiChildFlags.Border);
        DrawFilesPane();
        ImGui.EndChild();

        DrawPendingPopups();

        ImGui.End();
    }

    private static void DrawToolbar () {
        if (ImGui.Button("Create Script")) {
            _scriptName = "NewScript";
            _scriptPopupRequested = true;
        }
        ImGui.SameLine();
        ImGui.TextDisabled(GetDisplayPath(_selectedFolder));
        ImGui.Separator();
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
        DrawFolderNode(Dirs.AssetsPath, Path.GetFileName(Dirs.AssetsPath));

        if (!string.Equals(Path.GetFullPath(Dirs.Scenes), Path.GetFullPath(Path.Combine(Dirs.AssetsPath, "Scenes")), StringComparison.OrdinalIgnoreCase))
            DrawFolderNode(Dirs.Scenes, "Project Scenes");

        _forceOpen.Clear();
    }

    private void DrawFolderNode (string path, string label) {
        if (_forceOpen.Contains(path)) ImGui.SetNextItemOpen(true);

        bool open = ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen()) SelectFolder(path);

        DrawFolderDropTarget(path);

        if (ImGui.BeginPopupContextItem($"##FolderContext_{path}")) {
            DrawCreateContext(path);
            if (ImGui.MenuItem("Rename")) QueueRename(path);
            ImGui.EndPopup();
        }

        if (open) {
            foreach (string dir in Directory.GetDirectories(path)) {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase)) continue;
                DrawFolderNode(dir, name);
            }
            ImGui.TreePop();
        }
    }

    private void DrawFilesPane () {
        if (!Directory.Exists(_selectedFolder)) {
            ImGui.TextDisabled("No folder selected");
            return;
        }

        ImGui.TextDisabled(GetDisplayPath(_selectedFolder));
        ImGui.Separator();

        foreach (string dir in Directory.GetDirectories(_selectedFolder)) {
            string name = Path.GetFileName(dir);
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

            if (ImGui.BeginPopupContextItem($"##FileFolderContext_{dir}")) {
                DrawCreateContext(dir);
                if (ImGui.MenuItem("Rename")) QueueRename(dir);
                ImGui.EndPopup();
            }
        }

        foreach (string file in Directory.GetFiles(_selectedFolder)) {
            string name = Path.GetFileName(file);
            bool selected = string.Equals(_selectedFile, file, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(name, selected)) OnFileSelected(file);
            if (selected && _scrollToSelection) {
                ImGui.SetScrollHereY();
                _scrollToSelection = false;
            }

            if (ImGui.BeginDragDropSource()) {
                EditorUI.SetAssetDragPayload(file);
                ImGui.TextUnformatted(name);
                ImGui.EndDragDropSource();
            }

            if (ImGui.BeginPopupContextItem($"##FileContext_{file}")) {
                if (IsSceneFile(file) && ImGui.MenuItem("Open")) OpenScene(file);
                if (ImGui.MenuItem("Rename")) QueueRename(file);
                ImGui.EndPopup();
            }

            if (IsSceneFile(file)
                && ImGui.IsItemHovered()
                && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
                OpenScene(file);
            }
        }

        _scrollToSelection = false;

        Vector2 remaining = ImGui.GetContentRegionAvail();
        ImGui.InvisibleButton("##ExplorerFilesDrop", new Vector2(-1f, MathF.Max(4f, remaining.Y)));
        DrawFolderDropTarget(_selectedFolder);

        if (ImGui.BeginPopupContextWindow("##ExplorerCreateContext", ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems)) {
            DrawCreateContext(_selectedFolder);
            ImGui.EndPopup();
        }
    }

    private static void SelectFolder (string path) {
        _selectedFolder = path;
        _selectedFile = null;
    }

    private static string GetDisplayPath (string path) {
        string root = Dirs.AssetsPath;
        if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return "src" + path[root.Length..];
        return path;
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

        if (_scriptPopupRequested) {
            ImGui.OpenPopup("ExplorerCreateScript");
            _scriptPopupRequested = false;
        }
        bool scriptOpen = true;
        if (ImGui.BeginPopupModal("ExplorerCreateScript", ref scriptOpen, ImGuiWindowFlags.AlwaysAutoResize)) {
            ImGui.TextUnformatted("Script name");
            ImGui.SetNextItemWidth(320f);
            bool submitted = ImGui.InputText("##ScriptName", ref _scriptName, 256,
                ImGuiInputTextFlags.EnterReturnsTrue);
            if (submitted || ImGui.Button("Create")) {
                ExecuteCreateScript();
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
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
                CreateMaterial(_createDirectory, name);
                break;
            case CreateKind.Shader:
                CreateShader(_createDirectory, name);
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

    private static void ExecuteCreateScript () {
        string name = _scriptName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        string? directory = FindGameProjectDirectory();
        if (directory is null) {
            Log.log("Could not locate the game project to create a script in.", LogType.warning);
            return;
        }

        string className = ToIdentifier(name);
        string path = GetUniquePath(directory, className, ".cs");
        File.WriteAllText(path, ScriptTemplate(className));
        Log.log($"Script created: {path}");
    }

    /// <summary>Game project folder = the directory holding the game's .csproj.</summary>
    private static string? FindGameProjectDirectory () {
        string root = Dirs.ProjectRoot;
        List<string> candidates = new();
        candidates.AddRange(Directory.EnumerateFiles(root, "*.csproj", SearchOption.TopDirectoryOnly));
        foreach (string directory in Directory.EnumerateDirectories(root))
            candidates.AddRange(Directory.EnumerateFiles(directory, "*.csproj", SearchOption.TopDirectoryOnly));

        string? project = candidates.FirstOrDefault(path => !IsEngineProject(path))
            ?? candidates.FirstOrDefault();
        return project is null ? null : Path.GetDirectoryName(project);
    }

    private static bool IsEngineProject (string projectPath) {
        string name = Path.GetFileNameWithoutExtension(projectPath);
        return string.Equals(name, "Editor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Engine", StringComparison.OrdinalIgnoreCase);
    }

    private static string ToIdentifier (string name) {
        System.Text.StringBuilder builder = new(name.Length);
        foreach (char c in name) {
            if (char.IsLetterOrDigit(c) || c == '_') builder.Append(c);
            else if (char.IsWhiteSpace(c) || c == '-') builder.Append('_');
        }

        string result = builder.ToString().Trim('_');
        if (result.Length == 0) result = "NewScript";
        if (char.IsDigit(result[0])) result = "_" + result;
        return result;
    }

    private static string ScriptTemplate (string className) {
        string nl = Environment.NewLine;
        return string.Join(nl,
            "using Engine;",
            "",
            "namespace Game;",
            "",
            "",
            $"public class {className} : IActionScript_Update {{",
            "",
            "    public void Update_AS () {",
            "",
            "    }",
            "",
            "}",
            "");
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
            if (ImGui.MenuItem("Material")) QueueCreate(directory, CreateKind.Material, "New Material", ".mat");
            if (ImGui.MenuItem("Shader")) QueueCreate(directory, CreateKind.Shader, "New Shader", ".shader");
            if (ImGui.MenuItem("Texture")) QueueCreate(directory, CreateKind.Texture, "New Texture", ".png",
                Path.Combine(Dirs.Textures, "white.png"));
            if (ImGui.MenuItem("HDR Texture")) QueueCreateFirstMatching(directory, CreateKind.HdrTexture, "New HDR Texture", ".hdr",
                Dirs.Textures);
            if (ImGui.MenuItem("Font")) QueueCreateFirstMatching(directory, CreateKind.Font, "New Font", ".ttf",
                Dirs.Fonts);
            if (ImGui.MenuItem("Audio Clip")) QueueCreateFirstMatching(directory, CreateKind.Audio, "New Audio", ".wav",
                Path.Combine(Dirs.AssetsPath, "Sounds"));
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

    private static void CreateMaterial (string directory, string name) {
        string path = GetUniquePath(directory, name, ".mat");
        AssetsEngine._mat_Lit.Clone().Save(path);
    }

    private static void CreateShader (string directory, string name) {
        string path = GetUniquePath(directory, name, ".shader");
        Shader shader = AssetsEngine._sh_Lit_Instanced.Clone(Path.GetFileNameWithoutExtension(path));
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

    static bool IsSceneFile (string path) {
        return string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase);
    }

    static void OpenScene (string path) {
        string fullPath = Path.GetFullPath(path);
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
    }

    void OnFileSelected (string path) {
        _selectedFile = path;
    }

}
