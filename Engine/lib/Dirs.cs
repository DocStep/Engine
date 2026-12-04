namespace Engine;


public static class Dirs {

    private static string? projectRoot;
    public static string Root { get; } = AppContext.BaseDirectory;
    public static string ProjectRoot => projectRoot ??= FindProjectRoot();
    /// The single asset root for the active project. During development this is
    /// the project's source `src` directory; packaged runs fall back to the
    /// executable's copied `src` directory.
    public static string AssetsPath {
        get {
            string projectAssets = System.IO.Path.Combine(ProjectRoot, "src");
            return Directory.Exists(projectAssets) ? projectAssets : System.IO.Path.Combine(Root, "src");
        }
    }
    public static string Shaders => System.IO.Path.Combine(AssetsPath, "Shaders");
    public static string Textures => System.IO.Path.Combine(AssetsPath, "Textures");
    public static string Models => System.IO.Path.Combine(AssetsPath, "Models");
    public static string Fonts => System.IO.Path.Combine(AssetsPath, "Fonts");
    public static string Scenes {
        get {
            string projectScenes = System.IO.Path.Combine(ProjectRoot, "Scenes");
            if (Directory.Exists(projectScenes)) return projectScenes;

            string gameScenes = System.IO.Path.Combine(ProjectRoot, "Game", "Scenes");
            if (Directory.Exists(gameScenes)) return gameScenes;

            return System.IO.Path.Combine(AssetsPath, "Scenes");
        }
    }
    public static string Data {
        get {
            string projectData = System.IO.Path.Combine(ProjectRoot, "Data");
            if (Directory.Exists(projectData)) return projectData;

            string parentData = System.IO.Path.Combine(Directory.GetParent(ProjectRoot)?.FullName ?? ProjectRoot, "Data");
            if (Directory.Exists(parentData)) return parentData;

            return System.IO.Path.Combine(Root, "Data");
        }
    }

    public static void InitializeProjectRoot (string? path) {
        if (string.IsNullOrWhiteSpace(path)) return;

        string fullPath = System.IO.Path.GetFullPath(path);
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException($"Project directory does not exist: {fullPath}");
        projectRoot = fullPath;
    }

    private static string FindProjectRoot () {
        string[] startPaths = { Environment.CurrentDirectory, Root };
        foreach (string startPath in startPaths) {
            for (DirectoryInfo? directory = new(startPath); directory is not null; directory = directory.Parent) {
                if (File.Exists(System.IO.Path.Combine(directory.FullName, "Game.csproj")))
                    return directory.FullName;
                // Game projects keep both source assets and persistent data at
                // their root. This also works for projects whose csproj is not
                // named Game.csproj. Require a project/solution file as well:
                // build output folders also end up with a copied `src` and a
                // runtime-created `Data`, and treating those as the project root
                // made the editor read (and tests write) stale copies under bin/.
                if (Directory.Exists(System.IO.Path.Combine(directory.FullName, "src"))
                    && Directory.Exists(System.IO.Path.Combine(directory.FullName, "Data"))
                    && HasProjectMarker(directory.FullName))
                    return directory.FullName;
                string gameProject = System.IO.Path.Combine(directory.FullName, "Game", "Game.csproj");
                if (File.Exists(gameProject))
                    return System.IO.Path.GetDirectoryName(gameProject)!;
            }
        }

        return Root;
    }

    private static bool HasProjectMarker (string directory) {
        try {
            return Directory.GetFiles(directory, "*.csproj").Length > 0
                || Directory.GetFiles(directory, "*.slnx").Length > 0
                || Directory.GetFiles(directory, "*.sln").Length > 0;
        }
        catch (Exception) {
            return false;
        }
    }

    /// Ensures all known directories exist on disk
    public static void EnsureExist () {
        EnsureExist(AssetsPath);
        EnsureExist(Shaders);
        EnsureExist(Textures);
        EnsureExist(Models);
        EnsureExist(Fonts);
        EnsureExist(Scenes);
    }
    public static void EnsureExist (string path) {
        if (!Directory.Exists(path)) Directory.CreateDirectory(path);
    }

    /// Resolves a path relative to a base folder, e.g. Resolve(Textures, "player.png")
    public static string Path (string baseDir, string relativePath) {
        return System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, relativePath));
    }

    public static string ResolveAssetPath (string path) {
        if (System.IO.Path.IsPathRooted(path)) return path;
        if (path.Equals("src", StringComparison.OrdinalIgnoreCase)) return AssetsPath;
        string prefix = "src" + System.IO.Path.DirectorySeparatorChar;
        string alternatePrefix = "src" + System.IO.Path.AltDirectorySeparatorChar;
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(alternatePrefix, StringComparison.OrdinalIgnoreCase))
            return System.IO.Path.Combine(AssetsPath, path[4..]);
        return System.IO.Path.Combine(Root, path);
    }

    public static string ResolveAssetWritePath (string path) {
        if (System.IO.Path.IsPathRooted(path)) return path;
        if (path.Equals("src", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("src" + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("src" + System.IO.Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return ResolveAssetPath(path);
        return System.IO.Path.GetFullPath(path);
    }

}
