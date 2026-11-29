using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Editor.Graphics;


public enum BuildType {
    None,
    Grouped,
    SingleFile,
}


/// <summary>Validated input for one publish run. All paths are full paths.</summary>
public sealed class BuildRequest {
    public string ProjectPath { get; init; } = string.Empty;
    public string OutputPath { get; init; } = string.Empty;
    public string RuntimeIdentifier { get; init; } = string.Empty;
    public string StartScene { get; init; } = string.Empty;
    public bool FrameworkDependent { get; init; }
    public BuildType BuildType { get; init; } = BuildType.Grouped;
}


public readonly record struct BuildResult (bool Success, string Message);


/// <summary>
/// Publishes the game project and arranges the output folder.
/// No UI code here, so it can be used from the editor tab, a CLI or tests.
/// Events can fire on a background thread.
/// </summary>
public sealed class GameBuilder {

    private static readonly string[] OldArtifactPatterns = { "*.dll", "*.exe", "*.deps.json", "*.runtimeconfig.json", "*.pdb" };

    /// <summary>Short human-readable progress ("Publishing...", "Copying files...").</summary>
    public event Action<string>? StatusChanged;

    /// <summary>One line of dotnet stdout/stderr.</summary>
    public event Action<string>? OutputReceived;


    // ---------- Request / names / settings ----------

    public static bool TryCreateRequest (string projectPath, string outputPath, string runtimeIdentifier, BuildType buildType,
            [NotNullWhen(true)] out BuildRequest? request, out string error) =>
        TryCreateRequest(projectPath, outputPath, runtimeIdentifier, buildType, string.Empty, false, out request, out error);


    public static bool TryCreateRequest (string projectPath, string outputPath, string runtimeIdentifier, BuildType buildType,
            string startScene, bool frameworkDependent, [NotNullWhen(true)] out BuildRequest? request, out string error) {
        request = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(projectPath)) {
            error = "Select an existing .csproj file.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(outputPath)) {
            error = "Choose an output directory.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(runtimeIdentifier)) {
            error = "Enter a runtime identifier, such as win-x64.";
            return false;
        }

        string fullProject;
        string fullOutput;
        try {
            fullProject = Path.GetFullPath(projectPath);
            fullOutput = Path.GetFullPath(outputPath);
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) {
            error = $"Invalid path: {ex.Message}";
            return false;
        }

        if (!string.Equals(Path.GetExtension(fullProject), ".csproj", StringComparison.OrdinalIgnoreCase) || !File.Exists(fullProject)) {
            error = "Select an existing .csproj file.";
            return false;
        }

        request = new BuildRequest {
            ProjectPath = fullProject,
            OutputPath = fullOutput,
            RuntimeIdentifier = runtimeIdentifier.Trim(),
            StartScene = startScene?.Trim() ?? string.Empty,
            FrameworkDependent = frameworkDependent,
            BuildType = buildType,
        };
        return true;
    }


    /// <summary>
    /// Game name = AssemblyName from the .csproj, or the .csproj file name if it is not set.
    /// Rename the project and every name derived from it (settings folder, temp folder) follows.
    /// </summary>
    public static string GetGameName (string projectPath) {
        string name = Path.GetFileNameWithoutExtension(projectPath);
        try {
            string? assemblyName = XDocument.Load(projectPath).Descendants("AssemblyName").FirstOrDefault()?.Value.Trim();
            // "$(...)" means an MSBuild property we cannot evaluate here, so keep the file name.
            if (!string.IsNullOrEmpty(assemblyName) && !assemblyName.Contains("$("))
                name = assemblyName;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) {
            // Unreadable project: the file name is a good enough fallback.
        }

        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(name) ? "Game" : name;
    }


    public static string FindProjectFile () {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent) {
            string? projectPath = directory.EnumerateFiles("*.csproj", SearchOption.TopDirectoryOnly)
                .Select(file => file.FullName).FirstOrDefault();
            if (projectPath != null)
                return projectPath;
        }

        return string.Empty;
    }


    private static string GetSettingsPath (string projectPath) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        GetGameName(projectPath),
        "BuildTabOutputPath.txt");


    private static string GetStartSceneSettingsPath (string projectPath) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        GetGameName(projectPath),
        "BuildTabStartScene.txt");


    /// <summary>Returns the last saved output path for this game, or null. May throw IOException / UnauthorizedAccessException.</summary>
    public static string? LoadOutputPath (string projectPath) {
        if (string.IsNullOrWhiteSpace(projectPath))
            return null;
        string settingsPath = GetSettingsPath(projectPath);
        if (!File.Exists(settingsPath))
            return null;
        string saved = File.ReadAllText(settingsPath).Trim();
        return string.IsNullOrEmpty(saved) ? null : saved;
    }


    /// <summary>May throw IOException / UnauthorizedAccessException.</summary>
    public static void SaveOutputPath (string projectPath, string outputPath) {
        if (string.IsNullOrWhiteSpace(projectPath))
            return;
        string settingsPath = GetSettingsPath(projectPath);
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, outputPath);
    }


    /// <summary>Returns the last saved start scene, or null if no value was saved.</summary>
    public static string? LoadStartScene (string projectPath) {
        if (string.IsNullOrWhiteSpace(projectPath))
            return null;
        string settingsPath = GetStartSceneSettingsPath(projectPath);
        return File.Exists(settingsPath) ? File.ReadAllText(settingsPath).Trim() : null;
    }


    /// <summary>May throw IOException / UnauthorizedAccessException.</summary>
    public static void SaveStartScene (string projectPath, string startScene) {
        if (string.IsNullOrWhiteSpace(projectPath))
            return;
        string settingsPath = GetStartSceneSettingsPath(projectPath);
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, startScene);
    }


    // ---------- Actions ----------

    public async Task<BuildResult> PublishAsync (BuildRequest request) {
        string stagingPath = Path.Combine(Path.GetTempPath(), GetGameName(request.ProjectPath) + "Publish-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(stagingPath);

            StatusChanged?.Invoke("Publishing...");
            int exitCode = await RunDotnetPublishAsync(request, stagingPath);
            if (exitCode != 0)
                return new BuildResult(false, $"Publish failed with exit code {exitCode}.");

            StatusChanged?.Invoke("Copying files...");
            CopyPublishOutput(stagingPath, request.OutputPath, request.BuildType, request.StartScene);
            return new BuildResult(true, $"Publish succeeded: {request.OutputPath}");
        } catch (Win32Exception ex) {
            return new BuildResult(false, $"Could not start dotnet: {ex.Message}");
        } catch (IOException ex) {
            return new BuildResult(false, $"Publish I/O error: {ex.Message}");
        } catch (UnauthorizedAccessException ex) {
            return new BuildResult(false, $"Publish access error: {ex.Message}");
        } catch (InvalidOperationException ex) {
            return new BuildResult(false, $"Publish failed: {ex.Message}");
        } catch (Exception ex) when (ex is InvalidDataException or JsonException) {
            return new BuildResult(false, $"Invalid publish metadata: {ex.Message}");
        } finally {
            try {
                if (Directory.Exists(stagingPath))
                    Directory.Delete(stagingPath, recursive: true);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // Leftover temp files are harmless and must not hide the real build result.
            }
        }
    }


    public static BuildResult OpenOutputFolder (string outputPath) {
        if (string.IsNullOrWhiteSpace(outputPath))
            return new BuildResult(false, "Choose an output directory first.");

        try {
            string fullPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(fullPath);
            // Process.Start returns null when Windows hands the folder to an already running Explorer,
            // even though the folder opened. So null is not an error here.
            using Process? explorer = Process.Start(new ProcessStartInfo {
                FileName = fullPath,
                UseShellExecute = true,
            });
            return new BuildResult(true, $"Opened build folder: {fullPath}");
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) {
            return new BuildResult(false, $"Invalid build folder path: {ex.Message}");
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException) {
            return new BuildResult(false, $"Could not open build folder: {ex.Message}");
        }
    }


    /// <summary>
    /// Smoke test: starts the built exe with .NET host tracing on and waits 5 seconds.
    /// Still running = it started (it is then killed). Exited early = reports the exit code and what it printed.
    /// The full host trace is written to host-trace.txt in the output folder.
    /// </summary>
    public static async Task<BuildResult> RunWithTraceAsync (string projectPath, string outputPath) {
        string fullOutput = Path.GetFullPath(outputPath);
        string exePath = Path.Combine(fullOutput, GetGameName(projectPath) + ".exe");
        if (!File.Exists(exePath))
            return new BuildResult(false, $"Game exe not found: {exePath}");

        string tracePath = Path.Combine(fullOutput, "host-trace.txt");
        ProcessStartInfo info = new() {
            FileName = exePath,
            WorkingDirectory = fullOutput,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.Environment["COREHOST_TRACE"] = "1";
        info.Environment["COREHOST_TRACE_VERBOSITY"] = "4";
        info.Environment["COREHOST_TRACEFILE"] = tracePath;

        try {
            using Process process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the game.");
            Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errorTask = process.StandardError.ReadToEndAsync();

            bool exited = await Task.Run(() => process.WaitForExit(5000));
            if (!exited) {
                process.Kill(entireProcessTree: true);
                return new BuildResult(true, $"Game stayed alive for 5s (started fine, then stopped by the test). Trace: {tracePath}");
            }

            string printed = (await errorTask + await outputTask).Trim();
            if (printed.Length > 300)
                printed = printed.Substring(0, 300);
            return new BuildResult(false, $"Game exited right away, code 0x{process.ExitCode:X8}. Output: \"{printed}\"\nLast trace lines ({tracePath}):\n{ReadTraceTail(tracePath, 6)}");
        } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException) {
            return new BuildResult(false, $"Could not run the game: {ex.Message}");
        }
    }


    private static string ReadTraceTail (string tracePath, int lineCount) {
        try {
            return string.Join("\n", File.ReadLines(tracePath).TakeLast(lineCount));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return $"(could not read trace: {ex.Message})";
        }
    }


    // ---------- dotnet publish ----------

    private async Task<int> RunDotnetPublishAsync (BuildRequest request, string stagingPath) {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo {
            FileName = "dotnet",
            WorkingDirectory = Path.GetDirectoryName(request.ProjectPath)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        bool singleFile = request.BuildType == BuildType.SingleFile;
        List<string> args = new() {
            "publish", request.ProjectPath,
            "-c", "Release",
            "-o", stagingPath,
            "-r", request.RuntimeIdentifier,
            "-p:SelfContained=" + (!request.FrameworkDependent).ToString().ToLowerInvariant(),
            "-p:GameBuild=true",
            "-p:DebugType=none",
            "-p:DebugSymbols=false",
            "-p:GenerateDocumentationFile=false",
            "-p:SatelliteResourceLanguages=en",
            "-p:PublishSingleFile=" + singleFile.ToString().ToLowerInvariant(),
            //"-p:EngineIconScript=" + Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(GameBuilder).Assembly.Location)!, "..", "..", "..", "..", "Engine", "GenerateIcon.ps1")),
            //"-p:EngineIconPng=" + Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(GameBuilder).Assembly.Location)!, "..", "..", "..", "..", "Engine", "src", "Textures", "icon.png")),
        };
        if (singleFile) {
            if (!request.FrameworkDependent)
                args.Add("-p:EnableCompressionInSingleFile=true");
            args.Add("-p:IncludeNativeLibrariesForSelfExtract=true");
        }
        foreach (string arg in args)
            process.StartInfo.ArgumentList.Add(arg);

        if (!process.Start())
            throw new InvalidOperationException("The dotnet publish process could not be started.");

        Task outputTask = ReadLinesAsync(process.StandardOutput);
        Task errorTask = ReadLinesAsync(process.StandardError);
        await process.WaitForExitAsync();
        await Task.WhenAll(outputTask, errorTask);
        return process.ExitCode;
    }


    private async Task ReadLinesAsync (StreamReader reader) {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
            OutputReceived?.Invoke(line);
    }


    // ---------- Output layout ----------

    private static void CopyPublishOutput (string stagingPath, string outputPath, BuildType buildType, string startScene) {
        Directory.CreateDirectory(outputPath);

        foreach (string pattern in OldArtifactPatterns) {
            foreach (string oldFile in Directory.GetFiles(outputPath, pattern, SearchOption.TopDirectoryOnly))
                File.Delete(oldFile);
        }

        string runtimesPath = Path.Combine(outputPath, "runtimes");
        if (Directory.Exists(runtimesPath))
            Directory.Delete(runtimesPath, recursive: true);

        string libsPath = Path.Combine(outputPath, "libs");
        if (Directory.Exists(libsPath))
            Directory.Delete(libsPath, recursive: true);

        string mainAssemblyName = buildType == BuildType.Grouped ? GetMainAssemblyName(stagingPath) : string.Empty;
        HashSet<string> frameworkFiles = buildType == BuildType.Grouped
            ? GetFrameworkFileNames(Path.Combine(stagingPath, mainAssemblyName + ".deps.json"))
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        HashSet<string> movedLibraries = new(StringComparer.OrdinalIgnoreCase);
        foreach (string stagedFile in Directory.GetFiles(stagingPath, "*", SearchOption.TopDirectoryOnly)) {
            string fileName = Path.GetFileName(stagedFile);
            bool moveToLibs = buildType == BuildType.Grouped && IsGroupableLibrary(stagedFile, mainAssemblyName, frameworkFiles);

            string destination = Path.Combine(moveToLibs ? libsPath : outputPath, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(stagedFile, destination, overwrite: true);
            if (moveToLibs)
                movedLibraries.Add(fileName);
        }

        foreach (string stagedDirectory in Directory.GetDirectories(stagingPath, "*", SearchOption.TopDirectoryOnly))
            CopyDirectory(stagedDirectory, Path.Combine(outputPath, Path.GetFileName(stagedDirectory)));

        string startScenePath = Path.Combine(outputPath, "src", "Scenes", "BuildStartScene.txt");
        if (string.IsNullOrWhiteSpace(startScene)) {
            if (File.Exists(startScenePath)) File.Delete(startScenePath);
        } else {
            Directory.CreateDirectory(Path.GetDirectoryName(startScenePath)!);
            File.WriteAllText(startScenePath, startScene);
        }

        if (movedLibraries.Count > 0)
            UpdateDependencyPaths(Path.Combine(outputPath, mainAssemblyName + ".deps.json"), movedLibraries);
    }


    private static string GetMainAssemblyName (string stagingPath) {
        const string suffix = ".runtimeconfig.json";
        string? runtimeConfig = Directory.GetFiles(stagingPath, "*" + suffix, SearchOption.TopDirectoryOnly).FirstOrDefault();
        if (runtimeConfig is null)
            throw new InvalidDataException("The publish output has no .runtimeconfig.json.");
        string fileName = Path.GetFileName(runtimeConfig);
        return fileName.Substring(0, fileName.Length - suffix.Length);
    }


    /// <summary>
    /// Only the game's own and third-party managed assemblies go to libs/.
    /// Stay next to the exe: native DLLs (the runtime and OpenGL/GLFW/ImGui loaders look for them there),
    /// the main assembly, and everything that ships inside the .NET runtime pack (System.*, Microsoft.*, ...).
    /// </summary>
    private static bool IsGroupableLibrary (string path, string mainAssemblyName, HashSet<string> frameworkFiles) {
        if (!Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            return false;
        if (Path.GetFileNameWithoutExtension(path).Equals(mainAssemblyName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (frameworkFiles.Contains(Path.GetFileName(path)))
            return false;
        return IsManagedAssembly(path);
    }


    /// <summary>File names of every asset that comes from the self-contained runtime pack, read from the staged deps.json.</summary>
    private static HashSet<string> GetFrameworkFileNames (string depsPath) {
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        if (JsonNode.Parse(File.ReadAllText(depsPath)) is not JsonObject root || root["targets"] is not JsonObject targets)
            return names;

        foreach (KeyValuePair<string, JsonNode?> target in targets) {
            if (target.Value is not JsonObject libraries)
                continue;
            foreach (KeyValuePair<string, JsonNode?> library in libraries) {
                if (!library.Key.StartsWith("runtimepack.", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (string kind in new[] { "runtime", "native", "runtimeTargets" }) {
                    if (library.Value is JsonObject assets && assets[kind] is JsonObject kindAssets) {
                        foreach (KeyValuePair<string, JsonNode?> asset in kindAssets)
                            names.Add(Path.GetFileName(asset.Key));
                    }
                }
            }
        }

        return names;
    }


    private static bool IsManagedAssembly (string path) {
        try {
            _ = System.Reflection.AssemblyName.GetAssemblyName(path);
            return true;
        } catch (Exception ex) when (ex is BadImageFormatException or FileLoadException) {
            return false;
        }
    }


    /// <summary>Sets "localPath": "libs/..." on the "runtime" entries of moved assemblies in *.deps.json.</summary>
    private static void UpdateDependencyPaths (string depsPath, HashSet<string> movedLibraries) {
        JsonObject dependencies = JsonNode.Parse(File.ReadAllText(depsPath))?.AsObject()
            ?? throw new InvalidDataException($"Could not parse dependency manifest: {depsPath}");
        if (dependencies["targets"] is not JsonObject targets)
            throw new InvalidDataException($"Dependency manifest has no targets: {depsPath}");

        foreach (KeyValuePair<string, JsonNode?> target in targets) {
            if (target.Value is not JsonObject libraries)
                continue;
            foreach (KeyValuePair<string, JsonNode?> library in libraries) {
                if (library.Value is not JsonObject assets || assets["runtime"] is not JsonObject runtimeAssets)
                    continue;
                foreach (KeyValuePair<string, JsonNode?> asset in runtimeAssets.ToArray()) {
                    string fileName = Path.GetFileName(asset.Key);
                    if (!movedLibraries.Contains(fileName))
                        continue;

                    // The host ignores a changed asset key and still looks for the file by name in the app folder
                    // (that is why "Could not load assembly 'Engine'" happened). "localPath" is the field it uses
                    // for where the file really is, the same one it logs for native assets as local_path.
                    if (asset.Value is JsonObject assetInfo)
                        assetInfo["localPath"] = "libs/" + fileName;
                    else
                        runtimeAssets[asset.Key] = new JsonObject { ["localPath"] = "libs/" + fileName };
                }
            }
        }

        File.WriteAllText(depsPath, dependencies.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }


    private static void CopyDirectory (string sourcePath, string destinationPath) {
        Directory.CreateDirectory(destinationPath);
        foreach (string file in Directory.GetFiles(sourcePath, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(destinationPath, Path.GetFileName(file)), overwrite: true);
        foreach (string directory in Directory.GetDirectories(sourcePath, "*", SearchOption.TopDirectoryOnly))
            CopyDirectory(directory, Path.Combine(destinationPath, Path.GetFileName(directory)));
    }

}
