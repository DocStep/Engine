namespace Engine;


public sealed class EngineLaunchOptions {
    private EngineLaunchOptions (string[] arguments, bool editor, bool noFocus, string? scenePath, string? projectRoot,
        bool vulkan, bool openGL, bool engineMaterialGrid) {
        Arguments = arguments;
        IsEditor = editor;
        NoFocus = noFocus;
        ScenePath = scenePath;
        ProjectRoot = projectRoot;
        Vulkan = vulkan;
        OpenGL = openGL;
        EngineMaterialGrid = engineMaterialGrid;
    }

    public string[] Arguments { get; }
    public bool IsEditor { get; }
    /// <summary>Show the window without activating it, so a background run never steals focus.</summary>
    public bool NoFocus { get; }
    public string? ScenePath { get; }
    public string? ProjectRoot { get; }

    /// <summary><c>-vulkan</c>: force the Vulkan graphics API for this launch.</summary>
    public bool Vulkan { get; }
    /// <summary><c>-opengl</c>: force the OpenGL graphics API for this launch.</summary>
    public bool OpenGL { get; }
    /// <summary><c>-engine_material_grid</c>: opt in to the renderer's white-sphere test grid.</summary>
    public bool EngineMaterialGrid { get; }

    public static EngineLaunchOptions Parse (string[] arguments) {
        bool editor = false;
        bool noFocus = false;
        bool vulkan = false;
        bool openGL = false;
        bool engineMaterialGrid = false;
        string? scenePath = null;
        string? projectRoot = null;

        for (int i = 0; i < arguments.Length; i++) {
            string argument = arguments[i];
            if (argument == "-editor") {
                editor = true;
            } else if (argument == "-nofocus") {
                noFocus = true;
            } else if (argument == "-vulkan") {
                vulkan = true;
            } else if (argument == "-opengl") {
                openGL = true;
            } else if (argument == "-engine_material_grid") {
                engineMaterialGrid = true;
            } else if (argument == "-scene") {
                if (i + 1 >= arguments.Length || arguments[i + 1].StartsWith('-'))
                    throw new ArgumentException($"{argument} requires a scene name or path.");
                scenePath = arguments[++i];
            } else if (argument.StartsWith("-scene=", StringComparison.Ordinal)) {
                scenePath = argument["-scene=".Length..];
                if (string.IsNullOrWhiteSpace(scenePath))
                    throw new ArgumentException("-scene requires a scene name or path.");
            } else if (argument == "-project") {
                if (i + 1 >= arguments.Length || arguments[i + 1].StartsWith('-'))
                    throw new ArgumentException("-project requires a project directory.");
                projectRoot = arguments[++i];
            } else if (argument.StartsWith("-project=", StringComparison.Ordinal)) {
                projectRoot = argument["-project=".Length..];
                if (string.IsNullOrWhiteSpace(projectRoot))
                    throw new ArgumentException("-project requires a project directory.");
            }
        }

        return new EngineLaunchOptions(arguments, editor, noFocus, scenePath, projectRoot, vulkan, openGL, engineMaterialGrid);
    }
}
