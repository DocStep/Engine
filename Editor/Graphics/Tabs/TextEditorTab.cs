using ImGuiNET;

namespace Editor.Graphics;

/// <summary>
/// Plain-text editor for assets that are authored as source — shaders, JSON, txt, scripts.
/// The Explorer opens a file here via double-click (or its "Edit as Text" action), and the
/// whole tab is one multiline field so the text can be selected with the mouse and typed into
/// directly. Saves in place; Ctrl+S works from anywhere in the tab.
///
/// Undo/redo: edits feed the shared <see cref="EditorHistory"/> (so the toolbar buttons and
/// Ctrl+Z after leaving the field undo text too), and the tab services Ctrl+Z/Ctrl+Y itself
/// while the field has keyboard focus — the global shortcuts deliberately stay off then.
/// ImGui keeps its own copy of the text while a field is active, so a restore recreates the
/// item under a new id with focus requested; that is the only way to make it re-read the
/// buffer immediately (verified against ImGui 1.90: changing the string alone is ignored).
/// </summary>
public class TextEditorTab : IEditorTab {

    public string Name { get; set; } = "Text Editor";
    public bool isActive { get; set; } = false;

    private const uint maxTextLength = 4 * 1024 * 1024;

    private static string? pendingPath;

    private string? path;
    private string text = string.Empty;
    private string savedText = string.Empty;
    private bool dirty;
    private bool focusRequested;

    /// <summary>Text handed to the field last frame, used as the "before" of the next change.</summary>
    private string lastSubmittedText = string.Empty;
    /// <summary>Widget id revision; bumping it makes ImGui recreate the field from our buffer.</summary>
    private int fieldRevision;
    private bool refocusField;
    private bool fieldActive;

    /// <summary>Opens (or switches) the text tab to a file. The file is read on the next draw,
    /// so this is safe to call from inside another window's popup.</summary>
    public static void OpenFile (string path) {
        pendingPath = Path.GetFullPath(path);
        EditorTabs.Open("Text Editor");
    }

    public void Draw () {
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);
        EditorUI.DrawTabContext(this);

        if (pendingPath is not null) {
            LoadFile(pendingPath);
            pendingPath = null;
        }

        if (path is null) {
            ImGui.TextDisabled("Double-click a text asset in the Explorer, or use Edit as Text.");
            ImGui.End();
            return;
        }

        DrawToolbar();

        ImGuiIOPtr io = ImGui.GetIO();
        bool windowFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        bool saveShortcut = windowFocused && io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.S);
        if (saveShortcut && dirty) Save();

        /// Undo/redo while typing. The global shortcuts skip while a text field is focused,
        /// relying on the widget's own undo — which does not survive a focus change and has no
        /// redo. The tab claims the chords here and drives the shared history instead.
        if (windowFocused && io.WantTextInput && io.KeyCtrl) {
            if (ImGui.IsKeyPressed(ImGuiKey.Z) && !io.KeyShift) EditorHistory.Undo();
            else if (ImGui.IsKeyPressed(ImGuiKey.Y) || (ImGui.IsKeyPressed(ImGuiKey.Z) && io.KeyShift)) EditorHistory.Redo();
        }

        /// A restored value only reaches the field when it is recreated, so focus it here.
        bool refocus = focusRequested || refocusField;
        if (refocus) ImGui.SetKeyboardFocusHere();
        focusRequested = refocusField = false;

        /// The field fills the tab; AllowTabInput keeps Tab as indentation instead of
        /// focus navigation, which is what makes shader source editable at all. NoUndoRedo
        /// hands Ctrl+Z to the shared history instead of the widget's per-focus stack.
        Vector2 size = ImGui.GetContentRegionAvail();
        size.Y = MathF.Max(size.Y, ImGui.GetFrameHeight());
        if (ImGui.InputTextMultiline($"##TextEditorBody{fieldRevision}", ref text, maxTextLength, size,
                ImGuiInputTextFlags.AllowTabInput | ImGuiInputTextFlags.NoUndoRedo))
            RecordEdit();

        fieldActive = ImGui.IsItemActive();
        lastSubmittedText = text;

        ImGui.End();
    }

    private void DrawToolbar () {
        bool disabled = !dirty;
        if (disabled) ImGui.BeginDisabled();
        if (ImGui.Button("Save (Ctrl+S)")) Save();
        if (disabled) ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button("Reload")) LoadFile(path!);

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        string label = Path.GetFileName(path!);
        if (dirty) ImGui.TextColored(EditorUIStyle.AccentColor, label + " *");
        else ImGui.TextUnformatted(label);

        ImGui.SameLine();
        ImGui.TextDisabled(ExplorerTab.GetDisplayPath(path!));
        ImGui.Separator();
    }

    private void RecordEdit () {
        string before = lastSubmittedText;
        string after = text;
        dirty = !string.Equals(text, savedText, StringComparison.Ordinal);
        if (string.Equals(before, after, StringComparison.Ordinal)) return;

        string file = path!;
        /// Coalescing in EditorHistory turns a typing burst into one step (first "before",
        /// latest "after"), so this records one call per changed frame with no local buffer.
        EditorHistory.Record("textedit:" + file,
            () => RestoreText(file, before),
            () => RestoreText(file, after));
    }

    private void RestoreText (string file, string value) {
        /// History entries are file-scoped: undo on tab A must never overwrite tab B's text.
        if (!string.Equals(path, file, StringComparison.Ordinal)) return;
        text = value;
        lastSubmittedText = value;
        dirty = !string.Equals(text, savedText, StringComparison.Ordinal);
        if (fieldActive) {
            /// ImGui owns its own text while the field is active; recreating the item makes
            /// it initialise from this buffer on the next submit.
            fieldRevision++;
            refocusField = true;
            fieldActive = false;
        }
    }

    private void LoadFile (string file) {
        try {
            text = File.ReadAllText(file);
            savedText = text;
            lastSubmittedText = text;
            dirty = false;
            path = file;
            focusRequested = true;
            /// The field may still be active on a previous file's buffer: recreate it.
            fieldRevision++;
            fieldActive = false;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.log($"Could not open '{file}' as text: {ex.Message}", LogType.warning);
            path = null;
        }
    }

    private void Save () {
        if (path is null) return;
        try {
            File.WriteAllText(path, text);
            savedText = text;
            dirty = false;
            Log.log($"Saved {path}");
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.log($"Could not save '{path}': {ex.Message}", LogType.error);
        }
    }
}
