using Silk.NET.OpenGL;
using Engine.Graphics;
using Engine.Graphics.UI;
using static Engine.Graphics.Shader;
using Shader = Engine.Graphics.Shader;
using static Engine.AssetsEngine;

namespace Editor.Graphics;

/// Camera Matrix
/// Skybox
/// Opaque
/// Transparent
/// PP
/// Gizmos
/// UI

public class RendererEditor : Renderer {
    /// <summary>Second pipeline for the Game tab; nothing is rendered into it unless the tab is open.</summary>
    public readonly PostProcessStack GamePostProcess;

    public RendererEditor () : base() {
        Engine.Engine.Instance.de_UpdateAlways += DrawMaterialsGrid;
        Engine.Engine.Instance.de_UpdateAlways += DrawMaterialGrid;
        de_PreRender += DrawComponentGizmos;
        de_DrawAfterPostProcess += Gizmos.Draw;

        /// Editor views draw the grid/axes after post, so they need the scene depth copied into
        /// the output target to be occluded by geometry. The selection handle stays on top.
        PostProcess.OverlayComposite = true;

        GamePostProcess = new PostProcessStack {
            Tonemap = new PostProcessPass(_mat_Tonemap) {
                OnApply = shader => {
                    shader.SetFloat(uExposure, Camera!.Exposure);
                    shader.SetInt(uTonemapMode, (int)Camera!.TonemapMode);
                },
            },
        };
        GamePostProcess.Effects.Add(new PostProcessPass(_mat_Fxaa) { Ldr = true, });

        /// Selection outline: drawn as a screen-space pass, never as a grown copy of the mesh.
        /// The mask pass renders the selected meshes into an R8 coverage target after the
        /// scene; this LDR effect dilates that coverage and composites the ring over the
        /// tonemapped image, so the outline keeps a constant pixel width and follows the
        /// visible silhouette of any shape (flat planes included).
        _sh_SelectionMask = new Shader("src/Shaders/Gizmos/SelectionMask_Vertex.shader",
            "src/Shaders/Gizmos/SelectionMask_Fragment.shader", "SelectionMask", isLit: false);
        _sh_SelectionOutline = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader",
            "src/Shaders/PostProcessing/SelectionOutline_Fragment.shader", "SelectionOutline", isLit: false);
        _mat_SelectionOutline = new Material(_sh_SelectionOutline);
        _mat_SelectionOutline.SetVector3(uColor, Constants.cyan);
        _mat_SelectionOutline.SetFloat(uAlpha, 1f);
        _mat_SelectionOutline.SetFloat("uThickness", 2f);
        _selectionOutlinePass = new PostProcessPass(_mat_SelectionOutline) {
            Ldr = true,
            OnApply = shader => {
                shader.SetInt("uSelectionMask", 3);
                Renderer.GL.ActiveTexture(TextureUnit.Texture3);
                Renderer.GL.BindTexture(TextureTarget.Texture2D, PostProcess.SelectionMaskTexture);
                Vector2 size = PostProcess.PassSize;
                shader.SetVector2("uInvResolution", 1f/size.X, 1f/size.Y);
                /// Gizmo color lives in the Editor tab palette; read it every frame so a
                /// picker edit shows on the very next image.
                Vector4 color = EditorUIStyle.GizmoColor;
                shader.SetVector3(uColor, new Vector3(color.X, color.Y, color.Z));
            },
        };
        /// The outline is an overlay, not a post-processing effect: it runs after tonemap
        /// regardless of the PP master switch and never appears in the effects menu.
        PostProcess.Overlays.Add(_selectionOutlinePass);
    }

    Shader _sh_SelectionMask = null!;
    Shader _sh_SelectionOutline = null!;
    Material _mat_SelectionOutline = null!;
    PostProcessPass _selectionOutlinePass = null!;

    /// <summary>Final texture of the game-camera view.</summary>
    public uint GameViewTexture => GamePostProcess.OutputTexture;

    /// <summary>
    /// Renders the scene from the game camera into the Game tab's stack. Uses sceneItemCount
    /// as the queue limit so editor overlays (gizmos, wireframes) never leak into the game view.
    /// </summary>
    protected override void RenderAdditionalViews () {
        if (GameTab.WantsGameView) {
            Vector2 size = GameTab.RenderSize;
            Camera? gameCamera = Engine.Graphics.Camera.Main;
            if (size.X >= 1f && size.Y >= 1f && gameCamera is not null && !ReferenceEquals(gameCamera, MainCamera)) {
                /// Dynamic resolution from GameTab, which fits the aspect of the game window
                RenderView(GamePostProcess, gameCamera, sceneItemCount, (int)size.X, (int)size.Y);
                GameTab.OnRendered(size);

                /// Leave the editor's output FBO bound — text and other de_DrawUI draws land in the scene view
                PostProcess.BindOutputForOverlay();
            }
        }

        /// Solo prefab view: its own scene items, camera and post stack.
        if (PrefabTab.WantsPreview) {
            Vector2 size = PrefabTab.PreviewRenderSize;
            if (size.X >= 1f && size.Y >= 1f) {
                PrefabPreview.Render((int)size.X, (int)size.Y);
                PostProcess.BindOutputForOverlay();
            }
        }

        /// Material/shader thumbnails: tiny offscreen sphere renders, a couple per frame.
        if (AssetSpherePreview.RenderPending())
            PostProcess.BindOutputForOverlay();
    }

    /// <summary>
    /// Coverage mask of the selected meshes, drawn after the transparent pass against the scene
    /// depth so occluded pixels drop out. Secondary views (game tab, prefab preview) have no
    /// selection, and the outline effect must not tint their images.
    /// </summary>
    protected override void DrawSelectionMask (PostProcessStack stack) {
        if (!ReferenceEquals(stack, PostProcess)) return;

        List<GameObject> selection = Gizmos._gizmo_Selected.selection;
        bool any = Gizmos.drawSelectionOutline && Constants.drawGizmos && Gizmos.drawSelected && HasSelectedMesh(selection);
        _selectionOutlinePass.Enabled = any;
        if (!any) return;

        stack.BeginSelectionMask(depthTest: true);
        _sh_SelectionMask.Use();
        _sh_SelectionMask.SetMatrix4x4(uView, m4x4_View);
        _sh_SelectionMask.SetMatrix4x4(uProjection, m4x4_Projection);

        for (int i = 0; i < selection.Count; i++) {
            GameObject go = selection[i];
            if (!IsRenderedSelection(go)) continue;
            MeshComponent meshComp = go.GetComponent<MeshComponent>()!;
            _sh_SelectionMask.SetMatrix4x4(uModel, meshComp.gameObject.Transform.GetWorldMatrix());
            meshComp.Mesh!.Draw();
        }

        stack.EndSelectionMask();
        state.Reset(); /// The mask pass bound its own shader; the cache is stale.
    }

    static bool HasSelectedMesh (List<GameObject> selection) {
        for (int i = 0; i < selection.Count; i++)
            if (IsRenderedSelection(selection[i])) return true;
        return false;
    }

    /// <summary>Only objects the scene pass actually drew get a mask (and thus an outline).</summary>
    static bool IsRenderedSelection (GameObject go) {
        if (go is null or { Destroyed: true }) return false;
        if (!go.IsActiveInHierarchy) return false;
        MeshComponent? meshComp = go.GetComponent<MeshComponent>();
        return meshComp is { Enabled: true, Mesh: not null, };
    }

    protected override void Dispose () {
        base.Dispose();
        GamePostProcess.Dispose();
        _sh_SelectionMask.Dispose();
        _sh_SelectionOutline.Dispose();
    }

    void DrawComponentGizmos () => ComponentsGizmo.DrawAll(ComponentsManager.Instance.Components);

    /*public void EngineUpdate () {
        List<IComponentUpdate> list = ComponentManager.Instance.ComponentsUpdate;
        int count = list.Count;
        for (int c = 0; c < count; c++) {
            if (!list[c].Enabled) continue;
            list[c].Update();
        }
    }*/

    public override void SetTargetSize () {
        Stats.SceneSize = EditorUI.Instance.SceneAvail;
    }
    public override void PresentToBackbuffer () { }

    protected override Camera? MainCamera => CameraEditor.Instance;


    protected override void DrawSceneAll () {
        switch (Constants.drawMode) {
            case DrawMode.Normal:
                DrawScene();
                break;
            case DrawMode.Wireframe:
                DrawSceneWireframe();
                break;
            case DrawMode.NormalWireframe:
                DrawScene();
                DrawSceneWireframe();
                break;
        }
    }
    protected void DrawSceneWireframe () {
        GL.PolygonMode(TriangleFace.FrontAndBack, GLEnum.Line);

        /// Gizmo
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        /// Both
        GL.Disable(EnableCap.CullFace);

        /// DepthTest
        GL.Disable(EnableCap.DepthTest);
        GL.DepthMask(false);

        /// The queue's raw list is untouched by DrawScene (it only sorts indices), so this
        /// works after it in NormalWireframe mode. Two passes replace the old in-place sort:
        /// scene items as wireframe first, then everything else (UI) the normal way.
        IReadOnlyList<RenderData> items = queue.Items;
        int count = items.Count;

        for (int i = 0; i < count; i++) {
            RenderData info = items[i];
            if (info.material is null) continue;
            if (info.material.Pass == RenderPass.Opaque || info.material.Pass == RenderPass.Transparent)
                DrawInfoWireframe(info);
        }

        state.Reset(); /// DrawInfoWireframe bound its own shader, so the cache is stale

        for (int i = 0; i < count; i++) {
            RenderData info = items[i];
            if (info.material is null) continue;
            if (info.material.Pass != RenderPass.Opaque && info.material.Pass != RenderPass.Transparent)
                DrawRenderInfo(info);
        }

        GL.Enable(EnableCap.CullFace);
        GL.PolygonMode(TriangleFace.FrontAndBack, GLEnum.Fill);
    }
    /*protected void DrawGizmos () {
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        GL.Disable(EnableCap.CullFace);

        //GL.Disable(EnableCap.DepthTest);

        int count = RenderGizmoList.Count;
        for (int i = 0; i < count; i++) {
            RenderInfo info = RenderGizmoList[i];
            DrawRenderInfo(info);
            Shader shader = info.material.shader;
            //SetSceneUniformsUnlit(shader);
            //SetSceneUniformsLit(shader);
            //SetSceneUniformsSkybox(shader, _skybox.texture, _skybox.maxLod);

            //Matrix4x4 mesh_m4x4 = info.modelOverride ?? Matrix4x4.CreateScale(info.scale)
            //    *Matrix4x4.RotationEuler(info.rot)*Matrix4x4.Position(info.pos);
            //float[] mesh_uModel = Matrix4x4.ToArray(mesh_m4x4);
            //shader.SetMatrix4(Model, mesh_uModel);
            //info.material.Apply();

            //info.de_Pre?.Invoke();
            //info.mesh.Draw(info.primitiveType);
            //info.de_Post?.Invoke();
        }

        GL.Enable(EnableCap.CullFace);
        GL.PolygonMode(TriangleFace.FrontAndBack, GLEnum.Fill);
    }*/


    protected void DrawInfoWireframe (RenderData info) {
        if (Renderer.Instance.Camera is null) return;
        if (info.mesh is null) return;

        Shader shader = Gizmos._mat_GizmoWireframe.shader;

        shader.Use();
        SetSceneUniformsUnlit(shader, Renderer.Instance.Camera.CameraPos);

        shader.SetMatrix4x4(uModel, info.model);
        Gizmos._mat_GizmoWireframe.Apply();

        info.mesh.Draw(info.primitiveType);
    }



    /// Built once and reused — a new Material per cell per frame means no batching,
    /// per-frame garbage, and a fast-growing Material.Id
    static Material[] _gridMaterialsA = [];
    static int _gridTotalA = -1;

    static void BuildGridMaterials (ref Material[] cache, ref int cachedTotal, int total) {
        cache = new Material[total*total];
        for (int x = 0; x < total; x++) {
            float smoothnessAxis = total == 1 ? 0f : (float)x/(total - 1);
            for (int z = 0; z < total; z++) {
                float metallicAxis = total == 1 ? 0f : (float)z/(total - 1);
                Material mat = new Material(_mat_MaterialPreview);
                mat.SetVector3(uColor, Constants.white);
                mat.SetFloat(uSmoothness, Mathf.Lerp(0.1f, 1f, smoothnessAxis));
                mat.SetFloat(uMetallic, Mathf.Lerp(0.05f, 1f, metallicAxis));
                cache[x*total + z] = mat;
            }
        }
        cachedTotal = total;
    }


    private static float[] _gridSinX = [];
    private static float[] _gridCosZ = [];

    public static void DrawMaterialsGrid (float offsetX, float offsetZ, int testGridCount = Constants.materialsGridCount, float testGridDensity = 1f) {
        if (!Constants.drawMaterialsGrid || testGridDensity <= 0f) return;

        int total = GridCells(testGridCount, testGridDensity);
        if (total != _gridTotalA) BuildGridMaterials(ref _gridMaterialsA, ref _gridTotalA, total);

        AddWaveGrid(offsetX, offsetZ, total, 1f/testGridDensity, _mesh_Sphere, _gridMaterialsA, 1f);
    }
    public void DrawMaterialsGrid () => DrawMaterialsGrid(-14f, 0f);

    public static void DrawMaterialGrid (float offsetX, float offsetZ,
        int testGridCount = Constants.testMaterialSizeCount, float testGridDensity = 1f, bool autoScale = false) {
        if (!Constants.drawMaterialGrid || testGridDensity <= 0f) return;

        int total = GridCells(testGridCount, testGridDensity);
        float step = 1f/testGridDensity;

        /// autoScale: uniform scale = cell size, so neighbors don't overlap at any density
        AddWaveGrid(offsetX, offsetZ, total, step, _mesh_PlaneQuad, null, autoScale ? step : 1f);
    }
    public void DrawMaterialGrid () => DrawMaterialGrid(0f, 20f);


    /// cells per side, extent stays ~testGridCount units at any density
    static int GridCells (int count, float density) => Math.Max(1, (int)MathF.Round(count*density));

    /// Shared core. materials == null -> every cell uses _mat_Lit, otherwise materials[x*total + z]
    static void AddWaveGrid (float offsetX, float offsetZ, int total, float step, Mesh mesh, Material[]? materials, float scale) {
        Renderer renderer = Renderer.Instance;
        if (renderer is null) return;

        /// Reused buffers, only reallocated when the grid grows
        if (_gridSinX.Length < total) {
            _gridSinX = new float[total];
            _gridCosZ = new float[total];
        }

        float t = 2f*(float)Time.time;

        /// Trig depends on one axis only, so compute it once per row/column
        for (int i = 0; i < total; i++) {
            //_gridSinX[i] = 0.25f*MathF.Sin(i*step + offsetX + t);
            //_gridCosZ[i] = MathF.Cos(i*step + offsetZ + t);
            _gridSinX[i] = 0;
            _gridCosZ[i] = 0;
        }

        Matrix4x4 model = Matrix4x4.Identity;
        model.M11 = scale;
        model.M22 = scale;
        model.M33 = scale;

        for (int x = 0; x < total; x++) {
            float px = x*step + offsetX;
            float sx = _gridSinX[x];
            int row = x*total;
            for (int z = 0; z < total; z++) {
                /// Write translation directly instead of building a new matrix
                model.M41 = px;
                model.M42 = sx*_gridCosZ[z];
                model.M43 = z*step + offsetZ;

                renderer.AddRenderData(new RenderData() {
                    model = model,
                    mesh = mesh,
                    material = materials is null ? AssetsEngine._mat_Lit : materials[row + z],
                });
            }
        }
    }

}