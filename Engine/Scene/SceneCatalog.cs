using System;
using System.Collections.Generic;

namespace Engine;


/// <summary>
/// Named scenes that are built in code instead of loaded from a saved scene file.
/// Game code registers them at startup so the editor can list them: a procedural
/// showcase scene (like the EngineGame demo) has no file to browse to, and would
/// otherwise only be reachable through a command-line flag.
/// </summary>
public static class SceneCatalog {

    public readonly struct Entry {
        public readonly string Name;
        public readonly Action Build;

        public Entry (string name, Action build) {
            Name = name;
            Build = build;
        }
    }

    private static readonly List<Entry> entries = new List<Entry>();

    /// <summary>Scenes registered so far, in registration order.</summary>
    public static IReadOnlyList<Entry> Entries => entries;

    /// <summary>
    /// Adds a code-built scene to the catalog. Registering the same name twice is a
    /// no-op, so a host can register from both startup and an editor hook safely.
    /// </summary>
    public static void Register (string name, Action build) {
        if (string.IsNullOrWhiteSpace(name) || build is null) return;

        foreach (Entry entry in entries)
            if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
                return;

        entries.Add(new Entry(name, build));
    }
}
