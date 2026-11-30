namespace Engine;


/// Persists the last scene opened by the editor for the next editor launch.
/// The value is stored relative to the project root so it remains portable.
public static class EditorStartupScene {

    private const string FileName = "EditorLastScene.txt";

    private static string StatePath => Path.Combine(Dirs.Data, FileName);

    public static string? Load () {
        try {
            if (!File.Exists(StatePath)) return null;

            string stored = File.ReadAllText(StatePath).Trim();
            if (string.IsNullOrWhiteSpace(stored)) return null;

            if (Path.IsPathRooted(stored))
                return File.Exists(stored) ? Path.GetFullPath(stored) : null;

            string projectPath = Path.GetFullPath(Path.Combine(Dirs.ProjectRoot, stored));
            if (File.Exists(projectPath)) return projectPath;

            string outputPath = Path.GetFullPath(Path.Combine(Dirs.Root, stored));
            return File.Exists(outputPath) ? outputPath : null;
        } catch (IOException) {
            return null;
        } catch (UnauthorizedAccessException) {
            return null;
        }
    }

    public static void Remember (string scenePath) {
        try {
            string fullPath = Path.GetFullPath(scenePath);
            string projectRoot = Path.GetFullPath(Dirs.ProjectRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefix = projectRoot + Path.DirectorySeparatorChar;
            string stored = fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.GetRelativePath(projectRoot, fullPath).Replace('\\', '/')
                : fullPath;

            Directory.CreateDirectory(Dirs.Data);
            File.WriteAllText(StatePath, stored);
        } catch (IOException) {
            // Remembering the scene is convenience state; never block opening it.
        } catch (UnauthorizedAccessException) {
            // Remembering the scene is convenience state; never block opening it.
        }
    }
}
