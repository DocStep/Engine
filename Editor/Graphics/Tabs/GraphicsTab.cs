using ImGuiNET;

namespace Editor.Graphics;


public class GraphicsTab : IEditorTab {

    public string Name { get; set; } = "Graphics";
    public bool isActive { get; set; } = true;


    public void Draw () {
        /// A docked tab that is not the selected one in its node is hidden; Begin returns
        /// false. The inspector below reflects over the renderer's object graph, so skipping
        /// the body when the tab is not actually on screen keeps the cost off every other tab.
        if (!ImGui.Begin(Name, EditorTabs.TabWindowFlags)) {
            ImGui.End();
            return;
        }

        EditorUI.DrawTabContext(this);

        DrawFramePacingSettings();
        ImGui.Separator();
        ImGui.TextDisabled("Render quality");
        ImGui.Separator();
        EditorUI.DrawObject(Engine.Graphics.Renderer.Instance.Settings);
        /// Persist on release, not mid-drag: saving while a slider moves would write the file
        /// every frame.
        if (!ImGui.IsAnyItemActive()) EditorPreferences.SaveIfRenderingChanged();
        ImGui.TextDisabled("Ray tracing replaces the raster scene pass with analytic proxies and reuses tonemap/FXAA.");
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

    /// <summary>
    /// Frame cap and VSync. Both are runtime values, so they apply immediately. They are
    /// drawn through <see cref="EditorUI.DrawVar"/> so the row, the drag behaviour and the
    /// click-to-type entry are identical to the inspector's fields.
    /// </summary>
    private static void DrawFramePacingSettings () {
        bool vsync = EditorPreferences.VSync;
        EditorUI.DrawVar("VSync", ref vsync);
        if (vsync != EditorPreferences.VSync) {
            EditorPreferences.VSync = vsync;
            Windows.Window.VSync = vsync;
            EditorPreferences.Save();
        }

        int maxFps = EditorPreferences.MaxFPS;
        EditorUI.DrawVar("Max FPS", ref maxFps);
        maxFps = Math.Clamp(maxFps, 0, 1000);
        if (maxFps != EditorPreferences.MaxFPS) {
            EditorPreferences.MaxFPS = maxFps;
            Engine.Engine.SetFPSMax(maxFps);
            EditorPreferences.Save();
        }

        ImGui.TextDisabled(Engine.Engine.Instance.IsEditor
            ? "Max FPS caps gameplay simulation — the editor UI and viewport stay uncapped. 0 = no cap."
            : "0 runs uncapped.");

        ImGui.TextDisabled($"Render {Time.FPS} FPS   ·   Game {Time.GameFPS} FPS");
    }

    private static void DrawGizmoSettings () {
        ImGui.TextDisabled("Gizmos");
        ImGui.Separator();

        bool showGizmos = Engine.Graphics.Constants.drawGizmos;
        if (ImGui.Checkbox("Show gizmos", ref showGizmos))
            Engine.Graphics.Constants.drawGizmos = showGizmos;

        ImGui.SameLine();
        ImGui.TextDisabled("everything drawn over the scene");

        /// The per-category switches are meaningless while the master switch is off.
        ImGui.BeginDisabled(!showGizmos);

        bool drawSelected = Gizmos.drawSelected;
        if (ImGui.Checkbox("Selection handle", ref drawSelected))
            Gizmos.drawSelected = drawSelected;

        ImGui.SameLine();
        bool drawGrid = Gizmos.drawGrid;
        if (ImGui.Checkbox("Grid", ref drawGrid))
            Gizmos.drawGrid = drawGrid;

        ImGui.SameLine();
        bool drawAxes = Gizmos.drawWorldAxes;
        if (ImGui.Checkbox("World axes", ref drawAxes))
            Gizmos.drawWorldAxes = drawAxes;

        bool drawSun = Gizmos.drawSun;
        if (ImGui.Checkbox("Sun", ref drawSun))
            Gizmos.drawSun = drawSun;

        ImGui.SameLine();
        bool drawWidget = Gizmos.drawOrientationWidget;
        if (ImGui.Checkbox("Orientation widget", ref drawWidget))
            Gizmos.drawOrientationWidget = drawWidget;

        ImGui.EndDisabled();

        GizmoSelected gizmo = Gizmos._gizmo_Selected;

        if (EditorUI.DrawLabel("Gizmo Mode", gizmo.selectedGizmoMode) is Engine.Graphics.SelectedGizmoMode mode)
            gizmo.SetGizmoMode(mode);

        if (EditorUI.DrawLabel("World Space", gizmo.selectedGizmoWorldSpace) is bool worldSpace)
            gizmo.selectedGizmoWorldSpace = worldSpace;
    }

}
