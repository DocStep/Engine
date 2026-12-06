namespace Engine.Graphics;


/// <summary>Graphics API the engine can start with.</summary>
public enum GraphicsApi {
    OpenGL,
    Vulkan,
}


/// <summary>
/// Resolves which graphics API this launch should use. The renderer currently ships only the
/// OpenGL path; Vulkan is selectable and persisted (Graphics tab -> "Graphics API", or
/// <c>-vulkan</c> to force it for one launch) so the switch exists ahead of the backend.
/// When Vulkan is selected the startup logs the shortfall and runs OpenGL instead of failing
/// to create a window the rest of the engine could not draw into.
/// </summary>
public static class StartupGraphicsBackend {

    /// <summary>Set from the command line (-vulkan / -opengl) before the window is created.</summary>
    public static GraphicsApi? CommandLineOverride;

    /// <summary>What this launch uses after the fallback.</summary>
    public static GraphicsApi Active { get; private set; } = GraphicsApi.OpenGL;

    /// <summary>What was asked for, before the OpenGL-only fallback.</summary>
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
        requested ??= GraphicsApi.OpenGL;

        Requested = requested.Value;
        /// Only the OpenGL renderer exists, so that is what every launch actually uses.
        Active = GraphicsApi.OpenGL;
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
