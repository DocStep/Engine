using ImGuiNET;

namespace Editor.Graphics;


public class GraphicsTab : IEditorTab {

    public string Name { get; set; } = "Graphics";
    public bool isActive { get; set; } = true;


    public void Draw () {
        ImGui.Begin(Name);

        EditorUI.DrawTabContext(this);

        DrawFramePacingSettings();
        ImGui.Separator();
        DrawGizmoSettings();
        ImGui.Separator();
        EditorUI.DrawObject(typeof(Engine.Graphics.Lighting));
        ImGui.Separator();
        EditorUI.DrawObject(CameraEditor.Instance!);
        ImGui.Separator();
        EditorUI.DrawObject(Engine.Graphics.Renderer.Instance.PostProcess, 
            [new InspectorName(nameof(Engine.Graphics.Renderer.Instance.PostProcess.Effects))]);

        ImGui.End();
    }

    /// <summary>Frame cap and VSync. Both are runtime values, so they apply immediately.</summary>
    private static void DrawFramePacingSettings () {
        bool vsync = EditorPreferences.VSync;
        if (ImGui.Checkbox("VSync", ref vsync)) {
            EditorPreferences.VSync = vsync;
            Windows.Window.VSync = vsync;
            EditorPreferences.Save();
        }

        int maxFps = EditorPreferences.MaxFPS;
        ImGui.SetNextItemWidth(140f);
        if (ImGui.InputInt("Max FPS (0 = no cap)", ref maxFps)) {
            maxFps = Math.Clamp(maxFps, 0, 1000);
            EditorPreferences.MaxFPS = maxFps;
            Engine.Engine.SetFPSMax(maxFps);
            EditorPreferences.Save();
        }
    }

    private static void DrawGizmoSettings () {
        GizmoSelected gizmo = Gizmos._gizmo_Selected;

        if (EditorUI.DrawLabel("Gizmo Mode", gizmo.selectedGizmoMode) is Engine.Graphics.SelectedGizmoMode mode)
            gizmo.SetGizmoMode(mode);

        if (EditorUI.DrawLabel("World Space", gizmo.selectedGizmoWorldSpace) is bool worldSpace)
            gizmo.selectedGizmoWorldSpace = worldSpace;
    }

}
