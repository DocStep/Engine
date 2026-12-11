using Silk.NET.OpenGL;
using Engine.Graphics.UI;
using static Engine.Graphics.Shader;
using static Engine.AssetsEngine;

namespace Engine.Graphics;

/// Camera Matrix
/// Skybox
/// Opaque
/// Transparent
/// PP
/// Gizmos
/// UI

public class Renderer {
    public Renderer () {
        if (Instance is not null && Instance != this)
            throw new Exception($"[ctor] {typeof(Renderer)}.{nameof(Instance)} ({GetHashCode()}) is not null");
        Instance = this;

        Engine.Instance.de_Render += Render;
        Engine.Instance.de_Closing += Dispose;
        Windows.Window.FramebufferResize += OnFrameBufferResize;

        Gfx.Current = StartupGraphicsBackend.Active == GraphicsApi.Vulkan
            ? new GfxVulkan(Windows.Window)
            : new GfxGL(Windows.Window);
        gl = Gfx.Current;
        if (gl is GfxGL) GLDebug.Init();
        gl.FrontFace(FrontFaceDirection.CW);
        gl.ClearColor(Constants.clearColor.X, Constants.clearColor.Y, Constants.clearColor.Z, 1f);

        Skybox = new Skybox(_tex_Skybox);
        //Skybox = new Skybox(_hdr_Skybox);

        Shadow = new ShadowMap(Settings.ShadowResolution);
        PointShadows = new PointShadowMap();

        PostProcess = new PostProcessStack() {
            PresentDirect = GetType() == typeof(Renderer),
            Tonemap = new PostProcessPass(_mat_Tonemap) {
                //Ldr = true,
                OnApply = shader => {
                    shader.SetFloat(uExposure, Camera!.Exposure);
                    shader.SetInt(uTonemapMode, (int)Camera!.TonemapMode);

                    /// AO is multiplied in here instead of a separate full-resolution pass
                    PostProcessStack? stack = ActiveViewStack;
                    bool ao = stack is not null && stack.AOTexture != 0;
                    if (ao) {
                        GL.ActiveTexture(TextureUnit.Texture2);
                        GL.BindTexture(TextureTarget.Texture2D, stack!.AOTexture);
                        shader.SetInt(uAO, 2);
                    }
                    shader.SetInt(uAOEnabled, ao ? 1 : 0);

                    /// Bloom: emissive surfaces glow here instead of a separate composite pass
                    bool bloom = stack is not null && stack.BloomTexture != 0;
                    if (bloom) {
                        GL.ActiveTexture(TextureUnit.Texture3);
                        GL.BindTexture(TextureTarget.Texture2D, stack!.BloomTexture);
                        shader.SetInt(uBloom, 3);
                    }
                    shader.SetInt(uBloomEnabled, bloom ? 1 : 0);
                    shader.SetFloat(uBloomIntensity, Settings.BloomIntensity);
                }
            },
        };
        SsaoPass = new PostProcessPass(_mat_SSAO);
        SsaoBlurPass = new PostProcessPass(_mat_SSAO_Blur);
        BloomPrefilterPass = new PostProcessPass(_mat_BloomPrefilter);
        BloomBlurHPass = new PostProcessPass(_mat_BloomBlurH);
        BloomBlurVPass = new PostProcessPass(_mat_BloomBlurV);
        //PostProcess.Effects.Add(new PostProcessPass(_mat_Depth));
        //PostProcess.Effects.Add(new PostProcessPass(_mat_Grayscale));
        //PostProcess.Effects.Add(new PostProcessPass(_mat_Depth));
        //PostProcess.Effects.Add(new PostProcessPass(_mat_CameraFocus) { Ldr = true, });
        FxaaPass = new PostProcessPass(_mat_Fxaa) { Ldr = true, };
        PostProcess.Effects.Add(FxaaPass);
        //PostProcess.Effects.Add(new PostProcessPass(_mat_Vignette) { Ldr = true, });
        //PostProcess.Effects.Add(new PostProcessPass(_mat_Vignette) { Enabled = false, Ldr = true, });

        TextRenderer = new TextRenderer();


        /// Delegates
        de_DrawUI += TextRenderer.Draw;
    }

    public static Renderer Instance = null!;

    public Camera? Camera = null;

    //public Action? de_LateUpdate = null;

    public Action? de_PreRender = null;
    public Action? de_DrawPostScene = null;
    public Action? de_DrawAfterPostProcess = null;
    public Action? de_DrawUI = null;
    public Action? de_PostRender = null;


    protected readonly Gfx gl = null!; /// set in ctor — don't give this a field initializer, it creates a second throwaway GL context
    public static Gfx GL => Instance.gl;

    public Action? de_Dispose = null;

    public readonly Skybox? Skybox = null!;

    public ShadowMap Shadow = null!;
    public PointShadowMap PointShadows = null!;
    public SunLight? SunShadowLight; /// the sun the map was actually rendered for this frame

    protected readonly RenderQueue shadowQueue = new RenderQueue();
    protected Frustum lightFrustum = new Frustum();
    public readonly PostProcessStack PostProcess = null!;
    public readonly TextRenderer TextRenderer = null!;
    protected readonly PostProcessPass SsaoPass = null!;
    protected readonly PostProcessPass SsaoBlurPass = null!;
    protected readonly PostProcessPass BloomPrefilterPass = null!;
    protected readonly PostProcessPass BloomBlurHPass = null!;
    protected readonly PostProcessPass BloomBlurVPass = null!;
    protected readonly PostProcessPass FxaaPass = null!;

    /// <summary>Quality knobs, edited live from the Graphics tab.</summary>
    public RenderSettings Settings = new();

    /// <summary>
    /// Created on first use: the trace shaders are compiled lazily so a GLSL problem in the
    /// optional path cannot take down startup. A failed compile is remembered and the scene
    /// falls back to the raster path.
    /// </summary>
    private RayTracer? rayTracer;
    private bool rayTracerFailed;
    public RayTracer? GetRayTracer () {
        if (rayTracer is not null || rayTracerFailed) return rayTracer;
        try {
            rayTracer = new RayTracer();
        } catch (Exception exception) {
            rayTracerFailed = true;
            Log.log("Ray tracer disabled — shader failed: " + exception.Message, LogType.error);
        }
        return rayTracer;
    }


    /// Debug
    public Matrix4x4 m4x4_View = Matrix4x4.Identity;
    public Matrix4x4 m4x4_Projection = Matrix4x4.Identity;
    public Matrix4x4 m4x4_ProjectionUI = Matrix4x4.Identity;

    protected readonly RenderState state = new RenderState();
    protected readonly RenderQueue queue = new RenderQueue();
    protected Frustum frustum = new Frustum(); /// not readonly — a readonly struct field makes a defensive copy on every call

    /// <summary>Queue entries that belong to the scene itself, before editor overlays were added</summary>
    protected int sceneItemCount = int.MaxValue;
    /// <summary>Queue entries the current view may draw (secondary views exclude overlays)</summary>
    protected int viewItemLimit = int.MaxValue;
    /// <summary>Post-process stack of the view being rendered right now</summary>
    protected PostProcessStack viewPostProcess = null!;
    /// <summary>Pixel size of the view being rendered — secondary views can differ from Stats.SceneSize</summary>
    protected int viewWidth, viewHeight;
    /// <summary>Stack of the view currently being rendered; null outside RenderView (e.g. in post-process passes)</summary>
    public PostProcessStack? ActiveViewStack => viewPostProcess;
    /// <summary>Pixel size of the view being rendered right now — post-process passes tile by this</summary>
    public Vector2 ActiveViewSize => 0 < viewWidth && 0 < viewHeight
        ? new Vector2(viewWidth, viewHeight)
        : new Vector2(Width, Height);

    /// <summary>
    /// Bumped for every rendered view. Shaders use it to skip re-uploading the per-view
    /// scene uniforms (camera matrices, lights, shadows) when several materials share a shader.
    /// </summary>
    public int ViewVersion { get; private set; } = 1;

    protected Matrix4x4[] instanceModelScratch = [];

    public RendererStats Stats = new RendererStats();
    public int Width => (int)MathF.Round(Stats.SceneSize.X);
    public int Height => (int)MathF.Round(Stats.SceneSize.Y);

    protected System.Diagnostics.Stopwatch sw_Latency = new System.Diagnostics.Stopwatch();

    /// Cached so UpdateViewProjection only rebuilds the UI ortho matrix when size actually changes
    protected float lastProjWidth = -1f;
    protected float lastProjHeight = -1f;
    protected int transparentStart = -1;


    public virtual void Render () {
        gl.BeginFrame();
        FrameProfiler.Frame();

        /// Render
        Camera = MainCamera;
        StatsStart();
        if (Camera is null) {
            Log.log($"No {nameof(Graphics.Camera)} found");
            ClearRenderData();
            gl.EndFrame();
            return;
        }
        ComponentsManager.Instance.UpdateRenderComponents();

        /// Editor overlays (collider wireframes etc.) append to the queue after the scene
        /// data, so a secondary view can stop at this index and leave the gizmos out.
        sceneItemCount = queue.Items.Count;

        de_PreRender?.Invoke();

        SetTargetSize();

        long stage = FrameProfiler.Begin(FrameProfiler.Stage.Shadow);
        /// The ray-traced view computes its own analytic shadows, and the ambient view ignores
        /// sun shadow maps entirely, so only the raster mode renders them.
        if (Settings.Mode == RenderMode.Raster) DrawShadowPasses();
        FrameProfiler.End(FrameProfiler.Stage.Shadow, stage);

        RenderView(PostProcess, Camera, int.MaxValue);

        de_DrawPostScene?.Invoke();
        de_DrawAfterPostProcess?.Invoke();

        RenderAdditionalViews();

        /// Restore the primary camera matrices — gizmo picking and the scene view
        /// expect them after additional views have swapped the camera
        Camera = MainCamera;
        if (Camera is not null) UpdateViewProjection(Width, Height);

        FxaaPass.Enabled = Settings.FXAA;
        if (_mat_SSAO is MaterialSSAO aoMaterial) aoMaterial.sampleCount = Settings.AOSamples;

        /// UI Stage
        stage = FrameProfiler.Begin(FrameProfiler.Stage.UI);
        de_DrawUI?.Invoke();
        FrameProfiler.End(FrameProfiler.Stage.UI, stage);
        //ComponentManager.Instance.DrawRaw();

        stage = FrameProfiler.Begin(FrameProfiler.Stage.Present);
        PresentToBackbuffer();
        FrameProfiler.End(FrameProfiler.Stage.Present, stage);

        de_PostRender?.Invoke();

        Stats.Frame++;

        ClearRenderData();
        gl.EndFrame();

        //Log.log("Renderer", Stats.Frame, Windows.Window.Size, Stats.SceneSize);
        //Thread.Sleep(500);
    }

    /// <summary>
    /// Runs the full scene pipeline (sky, opaque, AO, transparents, post) into one post-process
    /// stack for one camera. Draws at most <paramref name="itemLimit"/> entries of the render queue.
    /// <paramref name="width"/>/<paramref name="height"/> override the target size (dynamic resolution
    /// for secondary views); -1 keeps the primary view size. <paramref name="drawSky"/> false leaves
    /// the scene target's transparent clear in place (asset thumbnails show a transparent background).
    /// </summary>
    protected void RenderView (PostProcessStack stack, Camera camera, int itemLimit, int width = -1, int height = -1, bool drawSky = true) {
        Camera = camera;
        viewPostProcess = stack;
        viewItemLimit = itemLimit;
        viewWidth = width > 0 ? width : Width;
        viewHeight = height > 0 ? height : Height;
        ViewVersion++;

        stack.Resize(viewWidth, viewHeight);
        UpdateViewProjection(viewWidth, viewHeight);
        state.Reset();

        /// Ray-traced mode replaces the whole raster scene path: no shadow sampling, no sky
        /// triangle, no AO. The trace writes straight into the view's HDR scene color, then the
        /// normal tonemap/FXAA chain runs as usual.
        if (Settings.Mode == RenderMode.RayTraced && RunRayTracedView(stack)) return;

        /// Super-sampled views keep the full normal buffer; the secondary view never runs AO
        stack.UseNormals = Settings.SSAO;
        stack.BeginScene();

        //SceneManager.ActiveScene?.DrawRaw();
        long stage = FrameProfiler.Begin(FrameProfiler.Stage.Opaque);
        DrawSceneAll();
        FrameProfiler.End(FrameProfiler.Stage.Opaque, stage);

        /// Sky last: it only shades pixels the opaque pass left at the far plane
        stage = FrameProfiler.Begin(FrameProfiler.Stage.Sky);
        if (drawSky) Skybox?.Draw();
        FrameProfiler.End(FrameProfiler.Stage.Sky, stage);

        stage = FrameProfiler.Begin(FrameProfiler.Stage.AO);
        if (Settings.SSAO) stack.RunAO(SsaoPass, SsaoBlurPass, Settings.SsaoDownscale);
        FrameProfiler.End(FrameProfiler.Stage.AO, stage);

        stack.EndNormalOutput();
        stage = FrameProfiler.Begin(FrameProfiler.Stage.Transparent);
        DrawTransparents();
        FrameProfiler.End(FrameProfiler.Stage.Transparent, stage);

        /// Editor selection coverage is drawn behind the scene (depth-tested, not written),
        /// so the post chain can dilate it into an outline. No-op in the base renderer.
        DrawSelectionMask(stack);

        stage = FrameProfiler.Begin(FrameProfiler.Stage.Post);
        if (Settings.Bloom) stack.RunBloom(BloomPrefilterPass, BloomBlurHPass, BloomBlurVPass, Settings.BloomResolution, Settings.BloomBlurPasses);
        else stack.ClearBloom();
        stack.Run();
        FrameProfiler.End(FrameProfiler.Stage.Post, stage);
    }

    /// <summary>
    /// One ray-traced scene view. Returns false when the tracer could not be created (shader
    /// compile failure), so the caller falls back to the raster path for this frame.
    /// </summary>
    private bool RunRayTracedView (PostProcessStack stack) {
        RayTracer? tracer = GetRayTracer();
        if (tracer is null) return false;

        stack.UseNormals = false;
        stack.BeginScene();
        stack.ClearAO();

        /// Optional raster fallback: draw the ordinary forward scene into the view target
        /// first and hand its color to the tracer. Rays that leave the proxy scene then take
        /// the raster pixel, so unsupported geometry shows the normal renderer instead of a
        /// black hole. Costs one extra raster scene pass, hence the opt-in toggle.
        uint fallbackTexture = 0;
        if (Settings.RTRasterFallback) {
            long rasterStage = FrameProfiler.Begin(FrameProfiler.Stage.Opaque);
            ViewVersion++;
            state.Reset();
            DrawSceneAll();
            Skybox?.Draw();
            stack.EndNormalOutput();
            DrawTransparents();
            FrameProfiler.End(FrameProfiler.Stage.Opaque, rasterStage);
            fallbackTexture = stack.SceneColorTexture;
            state.Reset();
        }

        long stage = FrameProfiler.Begin(FrameProfiler.Stage.Opaque);
        tracer.Render(stack, queue.Items, viewItemLimit, viewWidth, viewHeight, Settings, fallbackTexture);
        FrameProfiler.End(FrameProfiler.Stage.Opaque, stage);

        state.Reset(); /// RayTracer changed GL state behind the cache
        /// The tracer resolved its hit depths into the scene depth texture, so the mask pass
        /// culls occluded selection pixels here exactly like in the raster path.
        DrawSelectionMask(stack);

        stage = FrameProfiler.Begin(FrameProfiler.Stage.Post);
        if (Settings.Bloom) stack.RunBloom(BloomPrefilterPass, BloomBlurHPass, BloomBlurVPass, Settings.BloomResolution, Settings.BloomBlurPasses);
        else stack.ClearBloom();
        stack.Run();
        FrameProfiler.End(FrameProfiler.Stage.Post, stage);

        /// The raster path draws Canvas/UI queue items in DrawTransparents; the traced path
        /// returns before that, so UI would silently vanish. Draw them over the resolved image.
        DrawUIQueue();
        return true;
    }

    /// <summary>Draws RenderPass.UI queue items into the view's output target.</summary>
    protected void DrawUIQueue () {
        int limit = Math.Min(queue.Items.Count, viewItemLimit);
        if (limit <= 0) return;

        bool any = false;
        for (int i = 0; i < limit; i++)
            if (queue.Items[i].material is { Pass: RenderPass.UI }) { any = true; break; }
        if (!any) return;

        viewPostProcess.BindOutputForOverlay();
        /// In direct mode the overlay lands in the window's default framebuffer, whose depth
        /// buffer was never written this frame (the scene went to the offscreen target), so
        /// it holds undefined values and could reject every UI draw. Depthless matches the
        /// raster path, where UI is drawn after all opaque geometry with no scene depth.
        if (viewPostProcess.PresentDirect) gl.Disable(EnableCap.DepthTest);
        else { gl.Enable(EnableCap.DepthTest); gl.DepthFunc(DepthFunction.Lequal); }
        gl.DepthMask(false);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        state.Reset();
        ViewVersion++;

        for (int i = 0; i < limit; i++) {
            RenderData info = queue.Items[i];
            if (info.material is not { Pass: RenderPass.UI }) continue;
            DrawRenderInfo(info);
        }

        gl.DepthMask(true);
        gl.Disable(EnableCap.Blend);
        state.Reset();
    }

    /// <summary>
    /// Renders an isolated set of render items through the normal view pipeline, as if they
    /// were the whole scene (editor prefab preview). The raster path is forced — a preview
    /// has no scene proxies for the ray tracer. The real queue is restored afterwards, so
    /// this must run between the main view and the next frame.
    /// </summary>
    public void RenderItemsView (PostProcessStack stack, Camera camera, IReadOnlyList<RenderData> items, int width, int height, bool drawSky = true) {
        List<RenderData> backup = new(queue.Items);
        RenderMode mode = Settings.Mode;
        Settings.Mode = RenderMode.Raster;

        queue.Clear();
        shadowQueue.Clear();
        int savedSceneItemCount = sceneItemCount;
        sceneItemCount = items.Count;

        try {
            for (int i = 0; i < items.Count; i++) {
                queue.Add(items[i]);
                shadowQueue.Add(items[i]);
            }
            RenderView(stack, camera, int.MaxValue, width, height, drawSky);
        } finally {
            queue.Clear();
            shadowQueue.Clear();
            for (int i = 0; i < backup.Count; i++) {
                queue.Add(backup[i]);
                shadowQueue.Add(backup[i]);
            }
            sceneItemCount = savedSceneItemCount;
            Settings.Mode = mode;
        }
    }

    /// <summary>Extra views (editor game view) render after the primary one; overhead is zero otherwise.</summary>
    protected virtual void RenderAdditionalViews () { }

    /// <summary>
    /// Editor views draw a coverage mask of the current selection here — after the scene and
    /// before post — so the outline effect can consume it as an extra texture in the chain.
    /// The base renderer has no selection, so this is a no-op.
    /// </summary>
    protected virtual void DrawSelectionMask (PostProcessStack stack) { }
    public void ClearFrame () {
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit);
    }
    public void ClearRenderData () {
        queue.Clear();
        shadowQueue.Clear();
        transparentStart = -1;

        StatsEnd();
    }
    protected void StatsStart () {
        sw_Latency.Restart();

        Stats.DrawCalls = 0;
        Stats.PostProccessCalls = 0;
        Stats.DrawCallsUI = 0;
        Stats.WindowSize = new Vector2(Windows.Window.Size.X, Windows.Window.Size.Y);
        Stats.SceneSize = Stats.WindowSize;

        state.Reset();
    }
    protected void StatsEnd () {
        Stats.Latency = (float)sw_Latency.Elapsed.TotalMilliseconds;
    }
    public virtual void SetTargetSize () {
        Stats.SceneSize = new Vector2(Windows.Window.Size.X, Windows.Window.Size.Y);
    }
    public virtual void PresentToBackbuffer () {
        if (PostProcess.PresentDirect) return; /// the tonemap already landed in the backbuffer
        PostProcess.PresentToBackbuffer(); /// blit _outputFbo into fbo 0
    }

    public void AddRenderData (RenderData data) {
        queue.Add(data);
        shadowQueue.Add(data);
    }

    protected void UpdateViewProjection (float width, float height) {
        m4x4_View = Camera!.GetViewMatrix();

        float aspect = width/height;
        m4x4_Projection = Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(
            Camera.FOV*Mathf.Deg2Rad, aspect, Camera.Near, Camera.Far);

        /// Ortho only depends on width/height, not the camera — skip rebuilding it every frame
        if (width != lastProjWidth || height != lastProjHeight) {
            m4x4_ProjectionUI = Matrix4x4.CreateOrthographicOffCenter(0, width, height, 0, -1f, 1f);
            lastProjWidth = width;
            lastProjHeight = height;
        }
    }
    protected virtual Camera? MainCamera => Camera.Main;

    protected virtual void DrawSceneAll () {
        switch (Constants.drawMode) {
            case DrawMode.Normal:
                DrawScene();
                break;
        }
    }
    protected void DrawScene () {
        //Log.log("Objects");
        //int c = SceneManager.ActiveScene.Objects.Count;
        //for (int i = 0; i < c; i++) {
        //    Log.log(SceneManager.ActiveScene.Objects[i].Name);
        //}
        //DrawSame();
        //Log.log("RenderList", RenderList.Count);
        //int s = 0;
        //Log.log("depth", Renderer.GL.IsEnabled(EnableCap.DepthTest), Renderer.GL.GetBoolean(GetPName.DepthWritemask));

        frustum.Extract(m4x4_View*m4x4_Projection);
        queue.Build(frustum, Camera!.CameraPos, limit: viewItemLimit);

        int count = queue.Count;
        int idx = 0;
        transparentStart = count;
        while (idx < count) {
            RenderData first = queue[idx];

            /// Queue is sorted opaque first, so the first non-opaque item starts the post-PP part
            if (first.material.Pass != RenderPass.Opaque) {
                transparentStart = idx;
                break;
            }

            int runEnd = queue.RunEnd(idx);
            DrawInstancedRun(idx, runEnd);
            idx = runEnd;
        }
    }

    protected void DrawTransparents () {
        int count = queue.Count;
        if (transparentStart < 0 || count <= transparentStart) return;

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, viewPostProcess.SceneFbo);
        gl.DrawBuffer(GLEnum.ColorAttachment0);
        gl.Viewport(0, 0, (uint)viewWidth, (uint)viewHeight);
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.DepthMask(false);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        state.Reset(); /// RunAO changed GL state behind the cache
        /// The AO passes also overwrote texture unit 0 (skybox), so shaders drawn below must
        /// re-upload their scene uniforms even if they already did during the opaque pass
        ViewVersion++;

        int idx = transparentStart;
        while (idx < count) {
            RenderData first = queue[idx];
            if (first.material.Pass == RenderPass.UI) {
                DrawRenderInfo(first);
                idx++;
                continue;
            }
            int runEnd = queue.RunEnd(idx);
            DrawInstancedRun(idx, runEnd);
            idx = runEnd;
        }

        gl.DepthMask(true);
        gl.Disable(EnableCap.Blend);
        state.Reset();
    }

    public void DrawRenderInfo (RenderData info) {
        if (Camera is null || info.mesh is null || info.material is null) return;

        Shader shader = BindMaterial(info.material);
        shader.SetMatrix4x4(uModel, info.model);
        shader.SetInt(uShadingMode, info.shading);

        info.mesh.Draw(info.indexOffset, info.indexCount, info.primitiveType);
    }

    /// Draws queue items [startIndex, endIndexExclusive) as one instanced call
    protected void DrawInstancedRun (int startIndex, int endIndexExclusive) {
        int runLength = endIndexExclusive - startIndex;
        if (instanceModelScratch.Length < runLength) {
            instanceModelScratch = new Matrix4x4[runLength];
        }

        RenderData first = queue[startIndex];

        for (int i = 0; i < runLength; i++) {
            RenderData info = queue[startIndex + i];
            instanceModelScratch[i] = info.model;
        }

        Shader shader = BindMaterial(first.material);
        shader.SetInt(uShadingMode, first.shading);

        ReadOnlySpan<Matrix4x4> models = new(instanceModelScratch, 0, runLength);

        /// Double-sided transparent shells (glass spheres) need their back faces drawn
        /// before the front ones: with one unsorted two-sided draw, the far and near
        /// hemispheres interleave triangle by triangle, which showed up as moving "slices"
        /// of the inside depending on the camera angle.
        if (first.material.Face == RenderFace.Both && first.material.Pass == RenderPass.Transparent
            && !first.material.DepthWrite) {
            gl.Enable(EnableCap.CullFace);
            gl.CullFace(TriangleFace.Front);
            first.mesh.DrawInstanced(models, first.indexOffset, first.indexCount, first.primitiveType);
            gl.CullFace(TriangleFace.Back);
            first.mesh.DrawInstanced(models, first.indexOffset, first.indexCount, first.primitiveType);
            gl.Disable(EnableCap.CullFace);
            return;
        }

        first.mesh.DrawInstanced(models, first.indexOffset, first.indexCount, first.primitiveType);
    }

    /// Draws shadowQueue items [startIndex, endIndexExclusive) as one instanced depth-only call
    protected void DrawShadowRun (int startIndex, int endIndexExclusive) {
        int runLength = endIndexExclusive - startIndex;
        if (instanceModelScratch.Length < runLength) {
            instanceModelScratch = new Matrix4x4[runLength];
        }

        RenderData first = shadowQueue[startIndex];

        for (int i = 0; i < runLength; i++) {
            instanceModelScratch[i] = shadowQueue[startIndex + i].model;
        }

        /// Depth material instead of first.material: no scene uniforms, no material textures
        Shader shader = state.Bind(_mat_ShadowDepth);
        shader.SetMatrix4x4(Shader.uLightSpace, Shadow.LightSpace);

        /// state.Bind may apply the depth material's own cull mode, so force front-face culling after it
        gl.Enable(EnableCap.CullFace);
        gl.CullFace(TriangleFace.Back);

        first.mesh.DrawInstanced(new ReadOnlySpan<Matrix4x4>(instanceModelScratch, 0, runLength),
            first.indexOffset, first.indexCount, first.primitiveType);
    }


    /// Applies material GL state, shader, per-pass uniforms and material textures.
    /// Shared by DrawRenderInfo and DrawInstancedRun.
    public Shader BindMaterial (Material material) {
        /// Ambient mode draws every lit surface with the stylized smooth-lighting program; the
        /// material's own uniforms and textures are replayed onto it.
        Shader? overrideShader = null;
        if (Settings.Mode == RenderMode.Ambient && material.shader.isLit
            && material.Pass is RenderPass.Opaque or RenderPass.Transparent)
            overrideShader = AssetsEngine._sh_Ambient;

        Shader shader = state.Bind(material, overrideShader);

        if (material.Pass == RenderPass.UI) {
            /// One matrix upload, and UI shaders can be shared with world materials — always apply
            shader.SetMatrix4x4(uProjection, m4x4_ProjectionUI);
        } else if (shader.SceneUniformVersion != ViewVersion) {
            /// Per-view uniforms (camera matrices, lights, shadow maps) are uploaded once per view
            /// per shader. A materials grid can have a hundred materials sharing one shader —
            /// re-uploading the whole scene uniform block per draw call used to dominate the frame.
            shader.SceneUniformVersion = ViewVersion;

            if (material.Pass is RenderPass.Opaque or RenderPass.Transparent) {
                SetSceneUniformsUnlit(shader, Camera!.CameraPos);
                if (Skybox is not null)
                    SetSceneUniformsSkybox(shader, Skybox.PrefilteredHandle, Skybox.MaxLod);
                Lighting.SetSceneUniformsLit(shader);
            }

            /// Shadow maps live on fixed texture units; bind them even when the shader is
            /// unlit so a later lit draw in the same view still samples the right texture
            Shadow.Bind(TextureUnit.Texture5);
            PointShadows.Bind(TextureUnit.Texture6);
            gl.ActiveTexture(TextureUnit.Texture0);
        }

        if (overrideShader is null) material.Apply();
        else material.ApplyTo(overrideShader);

        /// Animated shaders (wind sway, water, clouds) read uTime. It changes every frame, so
        /// it cannot ride the once-per-view scene uniform upload above; only shaders that
        /// declare it pay the extra uniform call.
        if (shader.ActiveUniforms.ContainsKey(uTime))
            shader.SetFloat(uTime, (float)Time.time);

        //int loc = GL.GetUniformLocation(shader._program, uEnvIntensity);
        //GL.GetUniform(shader._program, loc, out float v);
        //Log.log(material.Name, shader.Name, uEnvIntensity, v);
        return shader;
    }

    public void SetSceneUniformsUnlit (Shader shader, Vector3 viewPos) {
        shader.SetMatrix4x4(uView, m4x4_View);
        shader.SetMatrix4x4(uProjection, m4x4_Projection);
        shader.SetVector3(uViewPos, viewPos);
    }
    public static void SetSceneUniformsSkybox (Shader shader, uint prefilteredHandle, float maxLod) {
        /// Unit 0 belongs to the sky; always leave *something* bound there. Earlier this
        /// returned early when reflections were disabled or there was no prefiltered cubemap,
        /// so a shader that samples uSkybox (water, glass, fog) read whatever texture happened
        /// to be left on unit 0 — which looked like the scene/skybox being "broken" by water.
        if (!Constants.renderSkyboxReflection || prefilteredHandle == 0) {
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, Texture.White.Handle);
            shader.SetInt(Shader.uSkybox, 0);
            shader.SetFloat(uMaxReflectionLod, 0f);
            return;
        }

        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, prefilteredHandle);
        shader.SetInt(Shader.uSkybox, 0);
        shader.SetFloat(uMaxReflectionLod, maxLod);
    }


    //protected void DrawShadowPass () {
    //    DrawShadowPasses();
    //    //PostProcess.BeginScene();
    //}

    void DrawShadowPasses () {
        SunShadowLight = null;
        Array.Clear(PointShadows.Slots);
        if (!Lighting.UseShadow) return;

        /// The sun and point toggles are independent: turning sun shadows off must not
        /// silently disable point-light shadows (the Graphics tab shows them separately).
        if (Settings.Shadows) {
            if (Shadow.Size != Settings.ShadowResolution) Shadow.Resize(Settings.ShadowResolution);
            DrawSunShadowPass();
        }
        if (Settings.PointShadows) DrawPointShadowPass();

        GL.CullFace(TriangleFace.Back);
        state.Reset();
    }

    void DrawSunShadowPass () {
        SunLight? sun = Lighting.GetShadowSun();
        if (sun is not null) {
            Shadow.SetSun(sun.gameObject.Transform.Forward, Camera!.CameraPos, 
                Lighting.Light_Radius, Lighting.Light_Pad, Lighting.Light_Bias);
            lightFrustum.Extract(Shadow.LightSpace);
            shadowQueue.Build(lightFrustum, Camera.CameraPos, depthOnly: true);

            Shadow.Begin();
            Shader shader = BindDepthMaterial(_mat_ShadowDepth, true);
            shader.SetMatrix4x4(Shader.uLightSpace, Shadow.LightSpace);
            DrawDepthQueue(shadowQueue);
            Shadow.End();
            SunShadowLight = sun;
        }
    }

    void DrawPointShadowPass () {
        Lighting.PickPointShadowLights(PointShadows.Slots, Camera!.CameraPos);
        PointShadows.Begin();

        for (int slot = 0; slot < PointShadowMap.MaxLights; slot++) {
            PointLight? l = PointShadows.Slots[slot];
            if (l is null) continue;

            for (int face = 0; face < 6; face++) {
                Matrix4x4 vp = PointShadowMap.FaceMatrix(l.Position, l.Range, face);
                lightFrustum.Extract(vp);
                shadowQueue.Build(lightFrustum, l.Position, depthOnly: true);

                PointShadows.BeginFace(slot, face);
                Shader shader = BindDepthMaterial(_mat_PointShadowDepth, false); /// RH matrices flip winding, so no culling
                shader.SetMatrix4x4("uFaceViewProj", vp);
                shader.SetVector3("uLightPos", l.Position);
                shader.SetFloat("uLightRange", l.Range);
                DrawDepthQueue(shadowQueue);
            }
        }
        PointShadows.End();
    }

    Shader BindDepthMaterial (Material material, bool cullBack) {
        Shader shader = state.Bind(material);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthMask(true);
        GL.ColorMask(false, false, false, false);
        if (cullBack) {
            GL.Enable(EnableCap.CullFace);
            GL.CullFace(TriangleFace.Back);
        } else {
            GL.Disable(EnableCap.CullFace);
        }
        return shader;
    }

    void DrawDepthQueue (RenderQueue q) {
        int count = q.Count;
        int idx = 0;
        while (idx < count) {
            RenderData first = q[idx];
            int runEnd = q.RunEnd(idx);
            if (first.material.Pass == RenderPass.Opaque) DrawDepthRun(q, idx, runEnd);
            idx = runEnd;
        }
    }

    /// The depth material is already bound by the caller, so a run is only the instanced draw
    void DrawDepthRun (RenderQueue q, int startIndex, int endIndexExclusive) {
        int runLength = endIndexExclusive - startIndex;
        if (instanceModelScratch.Length < runLength) {
            instanceModelScratch = new Matrix4x4[runLength];
        }
        RenderData first = q[startIndex];
        for (int i = 0; i < runLength; i++) {
            instanceModelScratch[i] = q[startIndex + i].model;
        }
        first.mesh.DrawInstanced(new ReadOnlySpan<Matrix4x4>(instanceModelScratch, 0, runLength),
            first.indexOffset, first.indexCount, first.primitiveType);
    }




    protected void OnFrameBufferResize (Silk.NET.Maths.Vector2D<int> newSize) {
        gl.Viewport(newSize);
    }


    protected virtual void Dispose () {
        Engine.Instance.de_Render -= Render;
        Windows.Window.FramebufferResize -= OnFrameBufferResize;
        Engine.Instance.de_Closing -= Dispose;
        FrameProfiler.Dispose();

        TextRenderer.Dispose();

        rayTracer?.Dispose();
        Skybox?.Dispose();
        PostProcess.Dispose();

        de_Dispose?.Invoke();
    }

}