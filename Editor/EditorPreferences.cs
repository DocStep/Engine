using Newtonsoft.Json;

namespace Editor;


/// <summary>
/// Editor-only preferences: interface font, frame pacing and the render quality settings.
/// Kept next to the project's persistent data (like EditorLastScene.txt) so they are not
/// mixed with asset files.
/// </summary>
public static class EditorPreferences {

    private const string FileName = "EditorSettings.json";

    /// <summary>Font the editor ships with when the project has it in src/Fonts.</summary>
    public const string DefaultFont = "Consolas";

    private static string FilePath => Path.Combine(Dirs.Data, FileName);
    private static bool _loaded;

    /// <summary>Font file name under src/Fonts (without extension); null or empty = built-in ImGui font.</summary>
    public static string? Font { get; set; } = DefaultFont;
    /// <summary>Interface font pixel size; rebuilt into the font atlas when changed.</summary>
    public static float FontSize { get; set; } = DefaultFontSize;
    /// <summary>Frame cap in frames per second; 0 = uncapped.</summary>
    public static int MaxFPS { get; set; }
    /// <summary>Whether the window waits for the display refresh.</summary>
    public static bool VSync { get; set; }

    public const float DefaultFontSize = 16f;
    public const float MinFontSize = 9f;
    public const float MaxFontSize = 32f;


    public static void Load () {
        if (_loaded) return;
        _loaded = true;

        try {
            if (File.Exists(FilePath)) {
                PreferencesData? data = Json.Read<PreferencesData>(FilePath);
                if (data is not null) {
                    Font = string.IsNullOrWhiteSpace(data.Font) ? null : data.Font;
                    FontSize = data.FontSize > 0f
                        ? Math.Clamp(data.FontSize, MinFontSize, MaxFontSize)
                        : DefaultFontSize;
                    MaxFPS = Math.Max(0, data.MaxFPS);
                    VSync = data.VSync;
                    /// Palette first: EditorUI pushes it into ImGui right after Load.
                    Graphics.EditorUIStyle.Apply(data.Style);
                    if (data.Rendering is not null) {
                        /// Restored before the env flags are re-applied, so a benchmark run
                        /// still wins over whatever was last saved from the Graphics tab.
                        Engine.Graphics.Renderer.Instance.Settings = data.Rendering;
                        data.Rendering.ApplyEnvironmentOverrides();
                    }
                    _savedRendering = Snapshot(Engine.Graphics.Renderer.Instance.Settings);
                    return;
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            Log.log($"Could not read editor settings: {ex.Message}", LogType.warning);
        }

        /// First run: default to Consolas at the stock size, no frame cap and no VSync.
        Font = DefaultFont;
        FontSize = DefaultFontSize;
        MaxFPS = 0;
        VSync = false;

        /// Nothing saved yet, so the Graphics tab must not write a file until a value changes.
        _savedRendering = Snapshot(Engine.Graphics.Renderer.Instance.Settings);
    }

    public static void Save () {
        try {
            Engine.Graphics.RenderSettings settings = Engine.Graphics.Renderer.Instance.Settings;
            Json.Write(FilePath, new PreferencesData {
                Font = Font,
                FontSize = FontSize,
                MaxFPS = MaxFPS,
                VSync = VSync,
                Style = Graphics.EditorUIStyle.Capture(),
                Rendering = settings,
            });
            _savedRendering = Snapshot(settings);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            Log.log($"Could not save editor settings: {ex.Message}", LogType.warning);
        }
    }

    /// <summary>
    /// Saves when a Graphics-tab field changed this frame. The inspector edits the object
    /// directly, so the cheap JSON snapshot is the change detector.
    /// </summary>
    public static void SaveIfRenderingChanged () {
        Engine.Graphics.RenderSettings settings = Engine.Graphics.Renderer.Instance.Settings;
        if (Snapshot(settings) == _savedRendering) return;
        Save();
    }

    private static string Snapshot (Engine.Graphics.RenderSettings settings) =>
        JsonConvert.SerializeObject(settings);

    private static string _savedRendering = "";

    /// <summary>Pushes the pacing preferences into the running engine.</summary>
    public static void ApplyRendering () {
        Windows.Window.VSync = VSync;
        Engine.Engine.SetFPSMax(MaxFPS);
    }


    public class PreferencesData {
        public string? Font;
        public float FontSize;
        public int MaxFPS;
        public bool VSync;
        /// <summary>Editor tab palette; absent in files written before colors were persisted.</summary>
        public Graphics.EditorUIStyle.StyleData? Style;
        /// <summary>Render quality knobs from the Graphics tab (ray tracing included).</summary>
        public Engine.Graphics.RenderSettings? Rendering;
    }
}
