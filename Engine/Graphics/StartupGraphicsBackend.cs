namespace Engine.Graphics;


/// <summary>Graphics API the engine can start with.</summary>
public enum GraphicsApi {
    OpenGL,
    Vulkan,
}


/// <summary>
/// Resolves which graphics API this launch should use: command line (<c>-vulkan</c>/<c>-opengl</c>),
/// then <c>ENGINE_BACKEND</c>, then the persisted Graphics-tab choice, then a default. Both
/// backends are implemented; the renderer creates the corresponding device. A request the
/// device cannot satisfy is logged and fails the launch instead of silently drawing with the
/// other API.
///
/// The one exception is the editor: its ImGui UI is built on OpenGL, so an editor launch
/// always falls back to OpenGL (with a warning) even if Vulkan was requested. Packaged
/// builds have no editor and default to Vulkan when nothing was requested explicitly.
/// </summary>
public static class StartupGraphicsBackend {

    /// <summary>Set from the command line (-vulkan / -opengl) before the window is created.</summary>
    public static GraphicsApi? CommandLineOverride;

    /// <summary>This launch opens the editor, whose ImGui UI only runs on OpenGL.</summary>
    public static bool EditorLaunch { get; set; }

    /// <summary>This launch is a packaged build (no editor, libraries from "libs").</summary>
    public static bool Packaged { get; set; }

    /// <summary>What this launch uses.</summary>
    public static GraphicsApi Active { get; private set; } = GraphicsApi.OpenGL;

    /// <summary>What was asked for (after overrides, before device creation).</summary>
    public static GraphicsApi Requested { get; private set; } = GraphicsApi.OpenGL;

    public static GraphicsApi Resolve () {
        /// The environment beats the file, the command line beats both; matches how the
        /// render-quality overrides resolve.
        string? environment = Environment.GetEnvironmentVariable("ENGINE_BACKEND")?.ToLowerInvariant();
        GraphicsApi? requested = CommandLineOverride;
        if (requested is null) {
            requested = environment switch {
                "vulkan" => GraphicsApi.Vulkan,
                "opengl" or "gl" => GraphicsApi.OpenGL,
                _ => null,
            };
        }
        requested ??= ReadPersisted();
        requested ??= Packaged ? GraphicsApi.Vulkan : GraphicsApi.OpenGL;

        /// The editor UI is ImGui over OpenGL. A Vulkan editor would start with no panels at
        /// all, which reads as a hang; fall back to OpenGL with a clear log line instead.
        /// (Full-Vulkan editing would need ImGui's Vulkan backend and a shared device.)
        if (EditorLaunch && requested == GraphicsApi.Vulkan) {
            Log.log("The editor UI runs on OpenGL; starting OpenGL instead of Vulkan. Packaged builds default to Vulkan.", LogType.warning);
            requested = GraphicsApi.OpenGL;
        }

        Requested = requested.Value;
        /// Both backends exist now; a Vulkan request creates a Vulkan device. If the device
        /// cannot be created the renderer logs why and the launch fails rather than silently
        /// drawing with a different API.
        Active = requested.Value;
        return requested.Value;
    }

    /// <summary>
    /// The editor persists the Graphics-tab choice in Data/EditorSettings.json, which is loaded
    /// long after the window exists, so the raw JSON is read here before window creation.
    /// </summary>
    private static GraphicsApi? ReadPersisted () {
        try {
            string path = Path.Combine(Dirs.Data, "EditorSettings.json");
            if (!File.Exists(path)) return null;

            Newtonsoft.Json.Linq.JObject root = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
            Newtonsoft.Json.Linq.JToken? backend = root["Rendering"]?["Backend"];
            if (backend is null) return null;

            int value = backend.ToObject<int>();
            return Enum.IsDefined(typeof(GraphicsApi), value) ? (GraphicsApi)value : null;
        } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or Newtonsoft.Json.JsonException or FormatException or InvalidCastException) {
            Log.log($"Could not read the saved graphics API: {exception.Message}", LogType.warning);
            return null;
        }
    }

}
