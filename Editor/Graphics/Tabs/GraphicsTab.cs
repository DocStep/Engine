using ImGuiNET;

namespace Editor.Graphics;


public class GraphicsTab : IEditorTab {

    public string Name { get; set; } = "Graphics";
    public bool isActive { get; set; } = true;


    public void Draw () {
        ImGui.Begin(Name);

        EditorUI.DrawTabContext(this);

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

    private static void DrawGizmoSettings () {
        GizmoSelected gizmo = Gizmos._gizmo_Selected;

        if (EditorUI.DrawLabel("Gizmo Mode", gizmo.selectedGizmoMode) is Engine.Graphics.SelectedGizmoMode mode)
            gizmo.SetGizmoMode(mode);

        if (EditorUI.DrawLabel("World Space", gizmo.selectedGizmoWorldSpace) is bool worldSpace)
            gizmo.selectedGizmoWorldSpace = worldSpace;
    }

}
