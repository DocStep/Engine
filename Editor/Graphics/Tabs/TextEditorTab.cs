using ImGuiNET;

namespace Editor.Graphics;

/// <summary>
/// Plain-text editor for assets that are authored as source — shaders, JSON, txt, scripts.
/// The Explorer opens a file here via double-click (or its "Edit as Text" action), and the
/// whole tab is one multiline field so the text can be selected with the mouse and typed into
/// directly. Saves in place; Ctrl+S works from anywhere in the tab.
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

        bool saveShortcut = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows)
            && ImGui.GetIO().KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.S);
        if (saveShortcut && dirty) Save();

        /// The field fills the tab; AllowTabInput keeps Tab as indentation instead of
        /// focus navigation, which is what makes shader source editable at all.
        if (focusRequested) {
            ImGui.SetKeyboardFocusHere();
            focusRequested = false;
        }
        Vector2 size = ImGui.GetContentRegionAvail();
        size.Y = MathF.Max(size.Y, ImGui.GetFrameHeight());
        if (ImGui.InputTextMultiline("##TextEditorBody", ref text, maxTextLength, size, ImGuiInputTextFlags.AllowTabInput))
            dirty = !string.Equals(text, savedText, StringComparison.Ordinal);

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

    private void LoadFile (string file) {
        try {
            text = File.ReadAllText(file);
            savedText = text;
            dirty = false;
            path = file;
            focusRequested = true;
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
