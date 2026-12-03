using Newtonsoft.Json;

namespace Editor;


/// <summary>
/// Editor-only preferences: interface font and frame pacing. Kept next to the project's
/// persistent data (like EditorLastScene.txt) so they are not mixed with asset files.
/// </summary>
public static class EditorPreferences {

    private const string FileName = "EditorSettings.json";

    /// <summary>Font the editor ships with when the project has it in src/Fonts.</summary>
    public const string DefaultFont = "Consolas";

    private static string FilePath => Path.Combine(Dirs.Data, FileName);
    private static bool _loaded;

    /// <summary>Font file name under src/Fonts (without extension); null or empty = built-in ImGui font.</summary>
    public static string? Font { get; set; } = DefaultFont;
    /// <summary>Frame cap in frames per second; 0 = uncapped.</summary>
    public static int MaxFPS { get; set; }
    /// <summary>Whether the window waits for the display refresh.</summary>
    public static bool VSync { get; set; }


    public static void Load () {
        if (_loaded) return;
        _loaded = true;

        try {
            if (File.Exists(FilePath)) {
                PreferencesData? data = Json.Read<PreferencesData>(FilePath);
                if (data is not null) {
                    Font = string.IsNullOrWhiteSpace(data.Font) ? null : data.Font;
                    MaxFPS = Math.Max(0, data.MaxFPS);
                    VSync = data.VSync;
                    return;
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            Log.log($"Could not read editor settings: {ex.Message}", LogType.warning);
        }

        /// First run: default to Consolas, no frame cap and no VSync.
        Font = DefaultFont;
        MaxFPS = 0;
        VSync = false;
    }

    public static void Save () {
        try {
            Json.Write(FilePath, new PreferencesData {
                Font = Font,
                MaxFPS = MaxFPS,
                VSync = VSync,
            });
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            Log.log($"Could not save editor settings: {ex.Message}", LogType.warning);
        }
    }

    /// <summary>Pushes the pacing preferences into the running engine.</summary>
    public static void ApplyRendering () {
        Windows.Window.VSync = VSync;
        Engine.Engine.SetFPSMax(MaxFPS);
    }


    public class PreferencesData {
        public string? Font;
        public int MaxFPS;
        public bool VSync;
    }
}
