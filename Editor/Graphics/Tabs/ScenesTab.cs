using System.Linq;
using ImGuiNET;
using Engine;

namespace Editor.Graphics;


/// <summary>
/// Lists everything the editor can open as a scene without hunting through the file
/// explorer: code-built scenes registered in <see cref="SceneCatalog"/> (the procedural
/// EngineGame demo) and the saved scene files under <see cref="Dirs.Scenes"/>.
/// Opening one here also remembers it as the next editor launch's start scene.
/// </summary>
public class ScenesTab : IEditorTab {

    public string Name { get; set; } = "Scenes";
    public bool isActive { get; set; } = true;

    /// <summary>Scene files are cached: the folder rarely changes, and listing it every frame is disk I/O.</summary>
    private static List<string>? _sceneFiles;

    public void Draw () {
        bool visible = ImGui.Begin(Name, EditorTabs.TabWindowFlags);
        EditorUI.DrawTabContext(this);

        if (!visible) {
            ImGui.End();
            return;
        }

        Engine.Scene? active = SceneManager.ActiveScene;
        ImGui.TextDisabled(active is null ? "No active scene" : $"Active: {active.Name}");
        ImGui.Separator();

        DrawCodeScenes();
        ImGui.Spacing();
        DrawSceneFiles();

        ImGui.End();
    }

    private static void DrawCodeScenes () {
        ImGui.TextDisabled("Built in code");
        IReadOnlyList<SceneCatalog.Entry> entries = SceneCatalog.Entries;
        if (entries.Count == 0) {
            ImGui.TextDisabled("No code-built scenes are registered.");
            return;
        }

        foreach (SceneCatalog.Entry entry in entries) {
            if (!ImGui.Button(entry.Name))
                continue;

            /// Replacing the active scene destroys it, so a dirty scene must prompt first.
            EditorUI.RequestSceneChange(() => {
                try {
                    entry.Build();
                    Log.log($"Opened scene '{entry.Name}'");
                } catch (Exception exception) {
                    /// A scene builder runs game code inside the ImGui frame; report the
                    /// failure instead of taking the editor down with it.
                    Log.log($"Failed to open scene '{entry.Name}': {exception.Message}", LogType.error);
                }
            });
        }
    }

    private void DrawSceneFiles () {
        ImGui.TextDisabled("Scene files");

        if (ImGui.SmallButton("Refresh") || _sceneFiles is null)
            RefreshSceneFiles();

        if (_sceneFiles is null || _sceneFiles.Count == 0) {
            ImGui.TextDisabled($"No scene files in {Dirs.Scenes}");
            return;
        }

        foreach (string path in _sceneFiles) {
            string label = Path.GetRelativePath(Dirs.Scenes, path).Replace('\\', '/');
            if (!ImGui.Selectable(label))
                continue;

            EditorUI.RequestSceneChange(() => {
                try {
                    if (Engine.Scene.Load(path) is null)
                        Log.log($"Could not open scene: {path}", LogType.error);
                    else
                        EditorStartupScene.Remember(path);
                } catch (Exception exception) {
                    Log.log($"Failed to open scene '{path}': {exception.Message}", LogType.error);
                }
            });
        }
    }

    private static void RefreshSceneFiles () {
        try {
            if (!Directory.Exists(Dirs.Scenes)) {
                _sceneFiles = new List<string>();
                return;
            }

            _sceneFiles = Directory
                .GetFiles(Dirs.Scenes, "*.json", SearchOption.AllDirectories)
                /// Prefab files sit next to scenes and share the extension.
                .Where(path => !path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        } catch (IOException) {
            _sceneFiles = _sceneFiles ?? new List<string>();
        } catch (UnauthorizedAccessException) {
            _sceneFiles = _sceneFiles ?? new List<string>();
        }
    }
}
