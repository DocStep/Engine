using System.Linq;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Engine;


/// <summary>Common startup logic shared by every game built on the engine.</summary>
public static class GameLauncher {

    private const string LibrariesFolder = "libs";

    public static void Run (string[] args, LaunchSettings options) {
        bool editor = options.UseEditor && !options.Packaged && Environment.GetEnvironmentVariable("ENGINE_NO_EDITOR") is not "1";
        EngineLaunchOptions requested = EngineLaunchOptions.Parse(args);
        Dirs.InitializeProjectRoot(requested.ProjectRoot);
        bool explicitScene = requested.ScenePath is not null;

        if (options.Packaged) {
            ConfigureNativeLibraries();
            AssemblyLoadContext.Default.Resolving += ResolveGroupedLibrary;
        }

        string[] launchArgs = args.Where(a => a != "-editor").ToArray();
        if (editor) launchArgs = launchArgs.Append("-editor").ToArray();

        string? defaultScene = options.DefaultScene;
        if (editor && !explicitScene)
            defaultScene = EditorStartupScene.Load() ?? defaultScene;

        if (options.Packaged) {
            string buildScenePath = Path.Combine(AppContext.BaseDirectory, "src", "Scenes", "BuildStartScene.txt");
            if (File.Exists(buildScenePath)) {
                string configuredScene = File.ReadAllText(buildScenePath).Trim();
                if (!string.IsNullOrEmpty(configuredScene)) defaultScene = configuredScene;
            }
        }
        if (defaultScene is not null && EngineLaunchOptions.Parse(launchArgs).ScenePath is null)
            launchArgs = new[] { "-scene", defaultScene }.Concat(launchArgs).ToArray();

        new Engine(new EngineEntryPoint() {
            Arguments = launchArgs,
            Editor = editor,
            Packaged = options.Packaged,
            EditorRenderer = editor ? options.EditorRenderer : null,
            OnEditorLoad = editor ? options.OnEditorLoad : null,
            OnLoad = options.OnLoad,
        }).Run();
    }

    private static Assembly? ResolveGroupedLibrary (AssemblyLoadContext context, AssemblyName name) {
        if (string.IsNullOrEmpty(name.Name)) return null;
        string path = Path.Combine(AppContext.BaseDirectory, LibrariesFolder, name.Name + ".dll");
        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
    }

    private static void ConfigureNativeLibraries () {
        if (!OperatingSystem.IsWindows()) return;

        List<string> searchPaths = new();
        string libs = Path.Combine(AppContext.BaseDirectory, LibrariesFolder);
        if (Directory.Exists(libs)) searchPaths.Add(libs);
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string dirs)
            searchPaths.AddRange(dirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        string? native = searchPaths.FirstOrDefault(p =>
            Directory.Exists(p) && Directory.EnumerateFiles(p, "*.dll", SearchOption.TopDirectoryOnly).Any());
        if (native is not null && !SetDllDirectory(native))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to add '{native}' to the native library search path.");
    }

    [DllImport("kernel32.dll", EntryPoint = "SetDllDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectory (string path);

}
