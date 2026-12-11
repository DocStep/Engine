using System.Globalization;
using Engine;
using Engine.Graphics;
using Engine.Input;
using ImGuiNET;
using Newtonsoft.Json;

namespace Editor.Graphics;

/// <summary>
/// Central editor shortcut table. Chords are parsed from text ("Ctrl+Shift+Z") so the
/// Tools > Shortcuts window can rebind every command without recompiling; bindings
/// persist in <c>Data/EditorShortcuts.json</c>. A shortcut that fires consumes its
/// chord for the frame, so the same keystroke never reaches the scene camera.
/// </summary>
public static class EditorShortcuts {

    public sealed class Entry {
        public string Name = "";
        public string Binding = "";

        [JsonIgnore] public Keys Key;
        [JsonIgnore] public bool Ctrl;
        [JsonIgnore] public bool Shift;
        [JsonIgnore] public bool Alt;
        [JsonIgnore] public Action? Invoke;
        /// <summary>Shortcuts with a modifier may fire while a text field is focused (Ctrl+S).</summary>
        [JsonIgnore] public bool AllowWhileTyping;

        public Entry (string name, string binding, Action invoke, bool allowWhileTyping = false) {
            Name = name;
            Binding = binding;
            Invoke = invoke;
            AllowWhileTyping = allowWhileTyping;
            Parse();
        }

        public void Parse () => ParseBinding(Binding, out Ctrl, out Shift, out Alt, out Key);
    }

    private static string FilePath => Path.Combine(Dirs.Data, "EditorShortcuts.json");
    private static bool _loaded;

    public static readonly List<Entry> Entries = new();

    /// <summary>True when a shortcut with Ctrl/Alt held should win over scene navigation.</summary>
    public static bool SuppressSceneInput { get; private set; }
    /// <summary>The shortcut that fired this frame, if any (for tooltips/debug).</summary>
    public static Entry? Fired { get; private set; }

    public static void Load () {
        if (_loaded) return;
        _loaded = true;

        RegisterDefaults();

        try {
            if (!File.Exists(FilePath)) return;
            Dictionary<string, string>? saved = Json.Read<Dictionary<string, string>>(FilePath);
            if (saved is null) return;
            foreach (Entry entry in Entries) {
                if (!saved.TryGetValue(entry.Name, out string? binding) || string.IsNullOrWhiteSpace(binding)) continue;
                string previous = entry.Binding;
                entry.Binding = binding;
                entry.Parse();
                if (!Enum.IsDefined(entry.Key)) {
                    entry.Binding = previous;
                    entry.Parse();
                    Log.log($"Editor shortcut '{entry.Name}': unknown key in '{binding}', keeping {previous}", LogType.warning);
                }
            }
        } catch (Exception e) {
            Log.log($"Editor shortcuts: failed to load {FilePath}: {e.Message}", LogType.warning);
        }
    }

    private static void RegisterDefaults () {
        Entries.Clear();
        Add("Save Scene", "Ctrl+S", () => EditorUI.Instance?.SaveScene(), allowWhileTyping: true);
        /// Undo/redo stay off while a text field is focused: ImGui's input widgets keep their
        /// own undo stack, and firing the scene history here would consume Ctrl+Z before the
        /// text editor (or an inspector field) ever saw it.
        Add("Undo", "Ctrl+Z", () => EditorHistory.Undo());
        Add("Redo", "Ctrl+Y", () => EditorHistory.Redo());
        Add("Redo (alternate)", "Ctrl+Shift+Z", () => EditorHistory.Redo());
        Add("Focus Selected", "F", FocusSelected);
        Add("Follow Selected", "Ctrl+G", () => CameraEditor.Instance?.ToggleFollowSelected());
        Add("Gizmo Move", "1", () => Gizmos._gizmo_Selected.SetGizmoMode(SelectedGizmoMode.Position));
        Add("Gizmo Rotate", "2", () => Gizmos._gizmo_Selected.SetGizmoMode(SelectedGizmoMode.Rotation));
        Add("Gizmo Scale", "3", () => Gizmos._gizmo_Selected.SetGizmoMode(SelectedGizmoMode.Scale));

        void Add (string name, string binding, Action action, bool allowWhileTyping = false) =>
            Entries.Add(new Entry(name, binding, action, allowWhileTyping));
    }

    private static void FocusSelected () {
        if (Gizmos._gizmo_Selected.go_selected is { Destroyed: false } go)
            CameraEditor.Instance?.FocusAtPoint(go.Transform.Position);
    }

    /// <summary>Called once per editor frame, before the camera reads input.</summary>
    public static void Update () {
        Fired = null;
        bool ctrl = IsDown(Keys.LeftControl) || IsDown(Keys.RightControl);
        bool shift = IsDown(Keys.LeftShift) || IsDown(Keys.RightShift);
        bool alt = IsDown(Keys.LeftAlt) || IsDown(Keys.RightAlt);
        SuppressSceneInput = ctrl || alt;

        bool typing = ImGui.GetIO().WantTextInput;
        foreach (Entry entry in Entries) {
            if (entry.Key == Keys.None) continue;
            if (entry.Ctrl != ctrl || entry.Shift != shift || entry.Alt != alt) continue;
            if (!WindowInput.GetKeyDown(entry.Key)) continue;
            if (typing && !entry.AllowWhileTyping) continue;

            Fired = entry;
            try {
                entry.Invoke?.Invoke();
            } catch (Exception e) {
                Log.log($"Editor shortcut '{entry.Name}' failed: {e.Message}", LogType.warning);
            }
            return;
        }
    }

    private static bool IsDown (Keys key) => WindowInput.GetKey(key);

    /// <summary>/dev/null style parse: "Ctrl+Shift+Z" -> modifiers + key name.</summary>
    public static void ParseBinding (string text, out bool ctrl, out bool shift, out bool alt, out Keys key) {
        ctrl = shift = alt = false;
        key = Keys.None;
        string[] parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++) {
            string part = parts[i];
            if (i < parts.Length - 1) {
                switch (part.ToLowerInvariant()) {
                    case "ctrl" or "control": ctrl = true; continue;
                    case "shift": shift = true; continue;
                    case "alt": alt = true; continue;
                }
            }
            key = ParseKey(part);
        }
    }

    public static Keys ParseKey (string name) {
        if (Inputs.NameKeys.TryGetValue(name, out Keys named)) return named;
        if (Enum.TryParse(name, ignoreCase: true, out Keys parsed)) return parsed;
        /// "Space"/"Escape" also live in the action name table.
        foreach (KeyValuePair<Keys, string> pair in Inputs.KeysName)
            if (string.Equals(pair.Value, name, StringComparison.OrdinalIgnoreCase)) return pair.Key;
        return Keys.None;
    }

    public static string Describe (Entry entry) {
        List<string> parts = new();
        if (entry.Ctrl) parts.Add("Ctrl");
        if (entry.Shift) parts.Add("Shift");
        if (entry.Alt) parts.Add("Alt");
        if (entry.Key != Keys.None) parts.Add(Inputs.KeysName.TryGetValue(entry.Key, out string? name) ? name : entry.Key.ToString());
        return string.Join("+", parts);
    }

    public static void Save () {
        try {
            Dictionary<string, string> data = new();
            foreach (Entry entry in Entries) data[entry.Name] = entry.Binding;
            Json.Write(FilePath, data);
        } catch (Exception e) {
            Log.log($"Editor shortcuts: failed to save {FilePath}: {e.Message}", LogType.warning);
        }
    }

    public static void ResetDefaults () {
        RegisterDefaults();
        Save();
    }
}
