using System.Linq;
using Engine;

namespace Editor.Graphics;

/// <summary>
/// One browsable asset root. The Explorer no longer assumes a single <c>src</c> folder:
/// each project in the workspace (Engine, Editor, the game) contributes its own root, so
/// built-in engine shaders, editor icons and game assets are visibly separate instead of
/// being merged into — or hidden behind — the game's <c>src</c>.
/// Every root is writable: assets may be added straight into the engine or editor project
/// (they ship as part of the references just like the game's own assets).
/// </summary>
public sealed class AssetRoot {
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required bool ReadOnly { get; init; }
}

public static class AssetRoots {

    private static List<AssetRoot>? roots;

    /// <summary>Every root that exists on disk, in Engine → Editor → game order.</summary>
    public static IReadOnlyList<AssetRoot> All => roots ??= Discover();

    /// <summary>The writable game root (the project's <c>src</c>).</summary>
    public static string GameRoot => Dirs.AssetsPath;

    /// <summary>True when the root is the game project's own asset folder.</summary>
    public static bool IsGameRoot (AssetRoot root) =>
        string.Equals(System.IO.Path.GetFullPath(root.Path), System.IO.Path.GetFullPath(GameRoot),
            StringComparison.OrdinalIgnoreCase);

    public static AssetRoot? Containing (string fullPath) {
        string path = System.IO.Path.GetFullPath(fullPath);
        foreach (AssetRoot root in All) {
            string rootPath = System.IO.Path.GetFullPath(root.Path).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            if (path.Equals(rootPath, StringComparison.OrdinalIgnoreCase)) return root;
            if (path.StartsWith(rootPath + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return root;
        }
        return null;
    }

    /// <summary>True when the path lives in a repository root (Engine/Editor) rather than
    /// in the writable game project.</summary>
    public static bool IsReadOnly (string fullPath) => Containing(fullPath)?.ReadOnly == true;

    /// <summary>File name of the running game project, e.g. "EngineGame".</summary>
    private static string GameName () {
        string? entry = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        if (!string.IsNullOrWhiteSpace(entry)) return entry;

        string root = System.IO.Path.GetFullPath(Dirs.ProjectRoot).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        return System.IO.Path.GetFileName(root) is { Length: > 0 } name ? name : "Game";
    }

    private static List<AssetRoot> Discover () {
        List<AssetRoot> result = new();

        /// The engine repository sits next to the game's project folder. Its two projects
        /// keep their assets under their own <c>src</c>:
        ///   VS/Engine/Engine/Engine.csproj  →  VS/Engine/Engine/src
        ///   VS/Engine/Editor/Editor.csproj  →  VS/Engine/Editor/src
        string? parent = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Dirs.ProjectRoot));
        if (parent is not null) {
            string engineRepo = System.IO.Path.Combine(parent, "Engine");
            TryAdd(result, "Engine", System.IO.Path.Combine(engineRepo, "Engine", "src"),
                System.IO.Path.Combine(engineRepo, "Engine", "Engine.csproj"));
            TryAdd(result, "Editor", System.IO.Path.Combine(engineRepo, "Editor", "src"),
                System.IO.Path.Combine(engineRepo, "Editor", "Editor.csproj"));

            /// Older layout with Engine and Editor as separate repositories whose project
            /// files sit directly in the repository root (<c>Engine/src</c>, <c>Editor/src</c>).
            TryAdd(result, "Engine", System.IO.Path.Combine(engineRepo, "src"),
                System.IO.Path.Combine(engineRepo, "Engine.csproj"));
            TryAdd(result, "Editor", System.IO.Path.Combine(parent, "Editor", "src"),
                System.IO.Path.Combine(parent, "Editor", "Editor.csproj"));
        }

        string gameRoot = GameRoot;
        if (Directory.Exists(gameRoot))
            result.Add(new AssetRoot { Name = GameName(), Path = gameRoot, ReadOnly = false });

        return result;
    }

    private static void TryAdd (List<AssetRoot> roots, string name, string path, string marker) {
        if (!Directory.Exists(path) || !File.Exists(marker)) return;
        /// The game's src may itself sit next to the engine repository; only add distinct roots.
        if (roots.Any(root => string.Equals(System.IO.Path.GetFullPath(root.Path),
                System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))) return;
        roots.Add(new AssetRoot { Name = name, Path = path, ReadOnly = false });
    }
}
