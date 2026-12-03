using System.Linq;
using ImGuiNET;

namespace Editor.Graphics;


/// <summary>
/// Creates a new user script class inside the game project. Shared by the Explorer's
/// Create menu and the Inspector's Add Component list, so both entry points behave alike.
/// </summary>
public static class ScriptCreator {

    private static bool _popupRequested;
    private static string _name = "NewScript";
    private static string? _lastError;

    /// <summary>Opens the name modal. Drawn by <see cref="Draw"/> from the editor UI.</summary>
    public static void Request () {
        _name = "NewScript";
        _lastError = null;
        _popupRequested = true;
    }

    /// <summary>Draws the pending modal; call once per frame.</summary>
    public static void Draw () {
        if (_popupRequested) {
            ImGui.OpenPopup("Create Script");
            _popupRequested = false;
        }

        if (!ImGui.BeginPopupModal("Create Script", ImGuiWindowFlags.AlwaysAutoResize)) return;

        ImGui.TextUnformatted("Script name");
        ImGui.SetNextItemWidth(320f);
        bool submitted = ImGui.InputText("##ScriptName", ref _name, 256, ImGuiInputTextFlags.EnterReturnsTrue);
        if (submitted || ImGui.Button("Create")) {
            if (Create(_name) is not null) ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();

        if (_lastError is not null) ImGui.TextWrapped(_lastError);

        ImGui.EndPopup();
    }

    /// <summary>Writes a new script file; returns the created path or null on failure.</summary>
    public static string? Create (string name) {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name)) return null;

        string? directory = FindGameProjectDirectory();
        if (directory is null) {
            _lastError = "Could not locate the game project (a non-Engine .csproj) to create the script in.";
            Log.log(_lastError, LogType.warning);
            return null;
        }

        string className = ToIdentifier(name);
        string path = GetUniquePath(directory, className, ".cs");
        File.WriteAllText(path, ScriptTemplate(className));
        _lastError = null;
        Log.log($"Script created: {path} (rebuild the game project before it can be added as a component)");
        return path;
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

    private static string GetUniquePath (string directory, string name, string extension) {
        string path = Path.Combine(directory, name + extension);
        int suffix = 1;
        while (File.Exists(path) || Directory.Exists(path))
            path = Path.Combine(directory, $"{name} {suffix++}{extension}");
        return path;
    }
}
