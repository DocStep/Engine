using ImGuiNET;

namespace Editor.Graphics;


/// <summary>
/// Editor-only preferences. The font choice applies to every ImGui panel and is
/// persisted with the project, so the editor reopens the way it was left.
/// </summary>
public class EditorTab : IEditorTab {

    public string Name { get; set; } = "Editor";
    public bool isActive { get; set; } = true;


    public void Draw () {
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        DrawFontSetting();
        DrawStyleSetting();

        ImGui.End();
    }

    /// <summary>
    /// The editor palette, edited like any inspector object: <see cref="EditorUIStyle"/> is
    /// drawn through the reflective drawer, so its colors are ordinary color pickers. The
    /// fields are declared most-relevant-first, which is the order the drawer lists them in.
    /// </summary>
    private static void DrawStyleSetting () {
        ImGui.Spacing();
        ImGui.TextDisabled("Editor colors");
        ImGui.Separator();

        Vector4[] before = EditorUIStyle.SnapshotColors();
        EditorUI.DrawObject(typeof(EditorUIStyle));
        if (EditorUIStyle.ColorsChanged(before)) {
            EditorUIStyle.SetAccentColor();
            _styleDirty = true;
        }

        /// Persist on release, not mid-drag: the pickers only settle once the mouse is up,
        /// and saving every frame of a drag would rewrite the file dozens of times.
        if (_styleDirty && !ImGui.IsAnyItemActive()) {
            _styleDirty = false;
            EditorPreferences.Save();
        }
    }

    /// <summary>Palette changed this session and still needs writing on widget release.</summary>
    private static bool _styleDirty;

    private static void DrawFontSetting () {
        ImGui.TextDisabled("Interface font");
        ImGui.Separator();

        string current = EditorPreferences.Font ?? string.Empty;
        string currentLabel = string.IsNullOrEmpty(current) ? "Default (built-in)" : current;

        ImGui.SetNextItemWidth(260f);
        if (ImGui.BeginCombo("Font", currentLabel)) {
            if (ImGui.Selectable("Default (built-in)", string.IsNullOrEmpty(current))) {
                EditorPreferences.Font = null;
                EditorUI.Instance.RequestFont(null);
                EditorPreferences.Save();
            }

            foreach (string font in EditorUI.AvailableFonts()) {
                bool selected = string.Equals(font, EditorPreferences.Font, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(font, selected)) {
                    EditorPreferences.Font = font;
                    EditorUI.Instance.RequestFont(font);
                    EditorPreferences.Save();
                }
            }

            ImGui.EndCombo();
        }

        DrawFontSizeSetting();
    }

    private static void DrawFontSizeSetting () {
        float size = EditorPreferences.FontSize;

        ImGui.SetNextItemWidth(260f);
        ImGui.SliderFloat("Font size", ref size,
            EditorPreferences.MinFontSize, EditorPreferences.MaxFontSize, "%.0f px");

        /// The widget only writes the dragged value into `size` while it is active; by the
        /// release frame the drag state is gone and `size` reads back the stored value, so
        /// committing on IsItemDeactivatedAfterEdit() alone always saw the old size. Apply
        /// while the drag is active instead — the integer snapping keeps rebuilds rare.
        bool edited = ImGui.IsItemActive() || ImGui.IsItemDeactivatedAfterEdit();
        ImGui.SameLine();
        ImGui.TextDisabled("applies immediately");

        if (!edited) return;

        float snapped = MathF.Round(Math.Clamp(size, EditorPreferences.MinFontSize, EditorPreferences.MaxFontSize));
        if (MathF.Abs(snapped - EditorPreferences.FontSize) < 0.001f) return;

        EditorPreferences.FontSize = snapped;
        EditorUI.Instance.RequestFont(EditorPreferences.Font);
        EditorPreferences.Save();
    }

}
