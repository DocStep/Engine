using ImGuiNET;

namespace Editor.Graphics;


/// <summary>
/// Editor-only preferences. The font choice applies to every ImGui panel and is
/// persisted with the project, so the editor reopens the way it was left.
/// </summary>
public class EditorSettingsTab : IEditorTab {

    public string Name { get; set; } = "Editor";
    public bool isActive { get; set; } = true;


    public void Draw () {
        ImGui.Begin(Name);

        EditorUI.DrawTabContext(this);

        DrawFontSetting();

        ImGui.End();
    }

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
    }

}
