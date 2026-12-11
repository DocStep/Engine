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
        DrawSkyboxSettings();
        ImGui.Separator();
        DrawPostProcessSettings();

        ImGui.End();
    }

    /// <summary>Skybox material picked in this session; reloaded when the saved path changes.</summary>
    private static Engine.Graphics.Material? _skyboxMaterial;
    private static string _skyboxMaterialPath = "";

    /// <summary>
    /// Skybox section: choose a fullscreen sky material asset (procedural or cloud skybox).
    /// The material is drawn by the renderer instead of the equirect/HDR image; clearing it
    /// falls back to the texture sky.
    /// </summary>
    private static void DrawSkyboxSettings () {
        Engine.Graphics.RenderSettings settings = Engine.Graphics.Renderer.Instance.Settings;

        ImGui.TextDisabled("Skybox");
        ImGui.Separator();

        /// Reload when the path changed outside this panel (settings load, env override).
        string path = settings.SkyboxMaterialPath ?? "";
        if (!string.Equals(path, _skyboxMaterialPath, StringComparison.OrdinalIgnoreCase)) {
            _skyboxMaterialPath = path;
            _skyboxMaterial = null;
            if (path.Length > 0) {
                try { _skyboxMaterial = Assets.Load<Engine.Graphics.Material>(path); }
                catch (Exception ex) { Log.log($"Skybox material '{path}' failed to load: {ex.Message}", LogType.warning); }
            }
        }

        object? picked = EditorUI.DrawAssetReference("Skybox Material", _skyboxMaterial, typeof(Engine.Graphics.Material));
        if (picked is Engine.Graphics.Material material) {
            _skyboxMaterial = material;
            _skyboxMaterialPath = material.Path ?? "";
            settings.SkyboxMaterialPath = _skyboxMaterialPath;
        }
        if (_skyboxMaterial is not null) {
            ImGui.SameLine();
            if (ImGui.Button("Clear##SkyboxMaterial")) {
                _skyboxMaterial = null;
                _skyboxMaterialPath = "";
                settings.SkyboxMaterialPath = "";
            }
        }

        ImGui.TextDisabled("Fullscreen sky material; empty keeps the texture/HDR sky (it still lights the scene).");
    }

    /// <summary>
    /// Post-processing section: a master switch, then a plain list of every toggleable effect
    /// and its knobs. The selection outline is not listed — it is an overlay (see Gizmos), not
    /// an effect, and stays visible with post-processing off.
    /// </summary>
    private static void DrawPostProcessSettings () {
        Engine.Graphics.PostProcessStack pp = Engine.Graphics.Renderer.Instance.PostProcess;
        Engine.Graphics.RenderSettings settings = Engine.Graphics.Renderer.Instance.Settings;

        ImGui.TextDisabled("Post processing");
        ImGui.Separator();

        bool enabled = pp.Enabled;
        if (ImGui.Checkbox("Post processing", ref enabled)) pp.Enabled = enabled;

        ImGui.SameLine();
        ImGui.TextDisabled($"toggle key: {InputKeyName(Engine.Input.Inputs.PPToggle)}");

        ImGui.BeginDisabled(!enabled);

        /// Raw list: one checkbox per effect. FXAA lives in the pass list, but its persisted
        /// switch is the render setting, so the checkbox edits that (the renderer copies it
        /// into the pass every frame).
        for (int i = 0; i < pp.Effects.Count; i++) {
            Engine.Graphics.PostProcessPass pass = pp.Effects[i];
            if (IsFxaa(pass)) {
                bool fxaa = settings.FXAA;
                if (ImGui.Checkbox("FXAA", ref fxaa)) settings.FXAA = fxaa;
                continue;
            }
            bool on = pass.Enabled;
            if (ImGui.Checkbox(EffectName(pass), ref on)) pass.Enabled = on;
        }

        /// Bloom is not a chain pass — the tonemap adds its result back in — but it is listed
        /// here like one, with its own knobs instead of hiding inside the render-settings dump.
        bool bloom = settings.Bloom;
        if (ImGui.Checkbox("Bloom", ref bloom)) settings.Bloom = bloom;
        if (bloom) {
            EditorUI.DrawVar("Threshold", ref settings.BloomThreshold, Ranges.BloomThreshold);
            EditorUI.DrawVar("Soft knee", ref settings.BloomKnee, Ranges.BloomKnee);
            EditorUI.DrawVar("Intensity", ref settings.BloomIntensity, Ranges.BloomIntensity);
            EditorUI.DrawVar("Radius", ref settings.BloomRadius, Ranges.BloomRadius);
        }

        ImGui.EndDisabled();
    }

    /// <summary>Per-field ranges for the bloom knobs (applied when drawn as plain vars).</summary>
    private static class Ranges {
        public static readonly Attribute[] BloomThreshold = { new Engine.Range(0f, 5f), new Engine.ChangeStep(0.05f) };
        public static readonly Attribute[] BloomKnee = { new Engine.Range(0f, 1f), new Engine.ChangeStep(0.05f) };
        public static readonly Attribute[] BloomIntensity = { new Engine.Range(0f, 3f), new Engine.ChangeStep(0.05f) };
        public static readonly Attribute[] BloomRadius = { new Engine.Range(0.5f, 4f), new Engine.ChangeStep(0.1f) };
    }

    private static bool IsFxaa (Engine.Graphics.PostProcessPass pass)
        => string.Equals(pass.Material?.Name, "Fxaa", StringComparison.OrdinalIgnoreCase);

    /// <summary>Friendly menu label from the pass material's shader name.</summary>
    private static string EffectName (Engine.Graphics.PostProcessPass pass) {
        string name = pass.Material?.Name ?? "Effect";
        if (name.Equals("Fxaa", StringComparison.OrdinalIgnoreCase)) return "FXAA";

        /// "SelectionOutline" -> "Selection Outline"
        System.Text.StringBuilder sb = new System.Text.StringBuilder(name.Length + 4);
        for (int i = 0; i < name.Length; i++) {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1])) sb.Append(' ');
            sb.Append(name[i]);
        }
        return sb.ToString();
    }

    /// <summary>First key bound to an action, or the action name when it has no keys.</summary>
    private static string InputKeyName (string action) {
        if (Engine.Input.Inputs.Actions is not null
            && Engine.Input.Inputs.Actions.TryGetValue(action, out Engine.Input.InputsGroup? group)
            && group.Keys.Count > 0)
            return Engine.Input.Inputs.Key_Name(group.Keys[0]);
        return action;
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

        //ImGui.TextDisabled(Engine.Engine.Instance.IsEditor
        //    ? "Max FPS caps gameplay simulation - the editor UI and viewport stay uncapped. 0 = no cap."
        //    : "0 runs uncapped.");

        ImGui.TextDisabled($"Engine {Time.FPS} FPS | Game {Time.GameFPS} FPS");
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
        bool drawOutline = Gizmos.drawSelectionOutline;
        if (ImGui.Checkbox("Selection outline", ref drawOutline))
            Gizmos.drawSelectionOutline = drawOutline;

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
