using Silk.NET.OpenGL;
using static Engine.Graphics.Shader;
using static Engine.AssetsEngine;

namespace Engine.Graphics;


public class PostProcessStack : IDisposable {
    public PostProcessStack () {
        QuadVAO = Renderer.GL.GenVertexArray();
        Windows.Window.FramebufferResize += Resize;
        Engine.Instance.de_UpdateAlways += UpdateAlways;

        Resize(Renderer.Instance.Width, Renderer.Instance.Height);
    }

    [Hide] public static uint QuadVAO;

    public bool Enabled = true;
    public List<PostProcessPass> Effects = new List<PostProcessPass>();

    /// <summary>
    /// Passes that always run after tonemap — independent of the post-processing master switch
    /// and of the <see cref="Effects"/> list. Editor overlays that behave like UI (the selection
    /// outline) live here so turning post-processing off never hides them, and they never show
    /// up in the effects menu.
    /// </summary>
    [Hide] public List<PostProcessPass> Overlays = new List<PostProcessPass>();

    [Hide] int _width, _height;
    [Hide] uint _sceneNormal;
    [Hide] public uint SceneNormalTexture => _sceneNormal;

    /// Final Result
    [Hide] uint _sceneFbo;
    [Hide] uint _sceneColor, _sceneDepth, _pingDepth0, _pingDepth1, _pingDepth2;
    [Hide] uint[] _pingFbo = new uint[3];
    [Hide] uint[] _pingColor = new uint[3];

    [Hide] uint _outputFbo, _outputColor, _outputDepth;

    /// <summary>
    /// Binary coverage mask of the editor selection (R8), drawn by RendererEditor between the
    /// transparent pass and post. The outline effect dilates it into a ring, so the scene color
    /// itself is never touched by the mask draw.
    /// </summary>
    [Hide] uint _maskFbo, _maskColor;
    [Hide] public uint SelectionMaskTexture => _maskColor;

    /// <summary>Half/quarter-res AO targets; reused ping targets stay full-res for the effect chain</summary>
    [Hide] uint[] _aoFbo = new uint[2];
    [Hide] uint[] _aoColor = new uint[2];
    [Hide] int _aoWidth, _aoHeight;
    [Hide] int _aoScale;
    [Hide] public int AOScale => _aoScale;

    /// <summary>
    /// Blurred AO, consumed by the tonemap shader (which multiplies it into the scene color)
    /// instead of a separate full-resolution composite pass.
    /// </summary>
    [Hide] public uint AOTexture => _aoResult;
    [Hide] uint _aoResult = 0;

    /// <summary>
    /// Downsampled, blurred bright pass. The tonemap adds it back into the scene color, so
    /// emissive surfaces glow without a separate composite pass.
    /// </summary>
    [Hide] public uint BloomTexture => _bloomResult;
    [Hide] public Vector2 BloomSize => new(_bloomWidth, _bloomHeight);
    [Hide] uint _bloomResult = 0;
    [Hide] uint[] _bloomFbo = new uint[2];
    [Hide] uint[] _bloomColor = new uint[2];
    [Hide] int _bloomWidth, _bloomHeight, _bloomScale;

    /// <summary>
    /// Editor views draw gizmos and text into the output target after post, so they need the
    /// scene depth copied over and a scrubbed alpha channel. Game views skip both — that is a
    /// full-resolution depth+stencil blit and a full-screen clear per frame.
    /// </summary>
    public bool OverlayComposite = false;

    /// <summary>
    /// Game views tonemap straight into the backbuffer instead of an intermediate LDR target,
    /// removing a full-resolution blit. Editor views need the texture for ImGui, so they keep
    /// the extra target.
    /// </summary>
    public bool PresentDirect = false;

    [Hide] public uint SceneColorTexture { get; private set; }
    [Hide] public uint SceneFbo => _sceneFbo;
    [Hide] public uint OutputTexture => _outputColor;
    [Hide] public uint OutputDepth => _outputDepth;
    [Hide] public PostProcessPass Tonemap = null!; /// set by Renderer, always runs
    [Hide] readonly List<PostProcessPass> _chain = new List<PostProcessPass>();


    public void UpdateAlways () {
        if (Input.Inputs.Actions[Input.Inputs.PPToggle].pressedDown) {
            Enabled = !Enabled;
        }
    }

    public void RunAO (PostProcessPass ssao, PostProcessPass blur, int scale = 1) {
        if (!Enabled) {
            _aoResult = 0;
            return;
        }
        Gfx gl = Renderer.GL;

        scale = Math.Clamp(scale, 1, 4);
        EnsureAOTargets(scale);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _aoFbo[0]);
        SetDrawBuffer(_aoFbo[0]);
        PrepareFullscreenPass(_aoWidth, _aoHeight);
        ssao.Apply(_sceneColor, _sceneDepth);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _aoFbo[1]);
        SetDrawBuffer(_aoFbo[1]);
        PrepareFullscreenPass(_aoWidth, _aoHeight);
        blur.Apply(_aoColor[0], _sceneDepth);

        /// The tonemap pass multiplies this in; the old full-res composite pass is gone.
        _aoResult = _aoColor[1];
    }

    /// <summary>Views that never run AO (ray tracing) drop the previous result so tonemap skips it.</summary>
    public void ClearAO () => _aoResult = 0;

    /// <summary>
    /// Builds the bloom result: threshold+downsample the HDR scene, then separable blur
    /// iterations (H/V ping-pong) so the halo spreads without a wider kernel.
    /// </summary>
    public void RunBloom (PostProcessPass prefilter, PostProcessPass blurH, PostProcessPass blurV, int scale = 4, int iterations = 2) {
        if (!Enabled) {
            _bloomResult = 0;
            return;
        }

        scale = Math.Clamp(scale, 2, 8);
        iterations = Math.Clamp(iterations, 1, 4);
        EnsureBloomTargets(scale);
        Gfx gl = Renderer.GL;

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFbo[0]);
        SetDrawBuffer(_bloomFbo[0]);
        PrepareFullscreenPass(_bloomWidth, _bloomHeight);
        prefilter.Apply(_sceneColor, _sceneDepth);

        for (int iteration = 0; iteration < iterations; iteration++) {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFbo[1]);
            SetDrawBuffer(_bloomFbo[1]);
            PrepareFullscreenPass(_bloomWidth, _bloomHeight);
            blurH.Apply(_bloomColor[0], _sceneDepth);

            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFbo[0]);
            SetDrawBuffer(_bloomFbo[0]);
            PrepareFullscreenPass(_bloomWidth, _bloomHeight);
            blurV.Apply(_bloomColor[1], _sceneDepth);
        }

        /// The tonemap pass adds this in; views without bloom clear it.
        _bloomResult = _bloomColor[0];
    }

    public void ClearBloom () => _bloomResult = 0;

    /// <summary>Bloom targets are sized by their own scale, independent of the effect chain.</summary>
    void EnsureBloomTargets (int scale) {
        int w = Math.Max(1, _width/scale);
        int h = Math.Max(1, _height/scale);
        if (_bloomFbo[0] != 0 && scale == _bloomScale && w == _bloomWidth && h == _bloomHeight) return;

        for (int i = 0; i < 2; i++) {
            DeleteFramebuffer(_bloomFbo[i]);
            DeleteTexture(_bloomColor[i]);
            _bloomFbo[i] = 0;
            _bloomColor[i] = 0;
        }
        _bloomResult = 0;

        _bloomScale = scale;
        _bloomWidth = w;
        _bloomHeight = h;
        for (int i = 0; i < 2; i++)
            _bloomFbo[i] = CreateFbo(w, h, out _bloomColor[i], out _, withDepth: false, hdr: true);
    }

    /// <summary>AO targets are sized by the AO scale, independent of the effect-chain ping targets.</summary>
    void EnsureAOTargets (int scale) {
        int w = Math.Max(1, _width/scale);
        int h = Math.Max(1, _height/scale);
        if (_aoFbo[0] != 0 && scale == _aoScale && w == _aoWidth && h == _aoHeight) return;

        for (int i = 0; i < 2; i++) {
            DeleteFramebuffer(_aoFbo[i]);
            DeleteTexture(_aoColor[i]);
            _aoFbo[i] = 0;
            _aoColor[i] = 0;
        }

        _aoScale = scale;
        _aoWidth = w;
        _aoHeight = h;
        _aoFbo[0] = CreateAOColorFbo(w, h, out _aoColor[0]);
        _aoFbo[1] = CreateAOColorFbo(w, h, out _aoColor[1]);
    }

    public void Run () => Run(PresentDirect ? 0u : _outputFbo, PresentDirect);
    private void Run (uint finalTargetFbo, bool direct) {
        Renderer.GL.Disable(EnableCap.DepthTest);
        BuildChain();

        uint currentInput = _sceneColor;
        int last = _chain.Count - 1;

        for (int i = 0; i <= last; i++) {
            bool isLast = i == last;

            /// Pick a ping target that is not the current input
            int ping = 0;
            while (_pingColor[ping] == currentInput) ping++;

            uint targetFbo = isLast ? finalTargetFbo : _pingFbo[ping];

            Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, targetFbo);
            SetDrawBuffer(targetFbo);
            PrepareFullscreenPass();

            _chain[i].Apply(currentInput, _sceneDepth);

            if (!isLast) currentInput = _pingColor[ping];
        }

        if (OverlayComposite && !direct) {
            CopySceneDepth(finalTargetFbo);
            ForceOpaqueAlpha(finalTargetFbo);
        }
        Renderer.GL.DepthMask(true);
    }

    void BuildChain () {
        _chain.Clear();
        if (Enabled) {
            for (int i = 0; i < Effects.Count; i++) {
                if (Effects[i].Enabled && !Effects[i].Ldr) _chain.Add(Effects[i]);
            }
        }
        _chain.Add(Tonemap); /// forced
        if (Enabled) {
            for (int i = 0; i < Effects.Count; i++) {
                if (Effects[i].Enabled && Effects[i].Ldr) _chain.Add(Effects[i]);
            }
        }
        /// Overlays are not post-processing effects — they draw over the tonemapped image
        /// whether or not the effects chain is enabled.
        for (int i = 0; i < Overlays.Count; i++) {
            if (Overlays[i].Enabled) _chain.Add(Overlays[i]);
        }
    }

    public void Resize (int width, int height) {
        if (width <= 0 || height <= 0) return;
        if (_width == width && _height == height && _sceneFbo != 0) return;

        DeleteTargets();

        _width = width;
        _height = height;

        _sceneFbo = CreateFbo(width, height, out _sceneColor, out _sceneDepth, withDepth: true, hdr: true);
        AttachNormal(_sceneFbo, width, height);
        _pingFbo[0] = CreateFbo(width, height, out _pingColor[0], out _pingDepth0, withDepth: true, hdr: true);
        _pingFbo[1] = CreateFbo(width, height, out _pingColor[1], out _pingDepth1, withDepth: true, hdr: true);
        _pingFbo[2] = CreateFbo(width, height, out _pingColor[2], out _pingDepth2, withDepth: true, hdr: false);
        _outputFbo = CreateFbo(width, height, out _outputColor, out _outputDepth, withDepth: true, hdr: false);
    }
    public void Resize (Silk.NET.Maths.Vector2D<int> newSize) => Resize(newSize.X, newSize.Y);

    uint CreateFbo (int width, int height, out uint colorTex, out uint depthTex, bool withDepth, bool hdr) {
        uint fbo = Renderer.GL.GenFramebuffer();
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        SetDrawBuffer(fbo);

        InternalFormat colorFormat = hdr ? InternalFormat.Rgba16f : InternalFormat.Rgba8;
        PixelType colorType = hdr ? PixelType.Float : PixelType.UnsignedByte;

        colorTex = Renderer.GL.GenTexture();
        Renderer.GL.BindTexture(TextureTarget.Texture2D, colorTex);
        unsafe {
            Renderer.GL.TexImage2D(TextureTarget.Texture2D, 0, colorFormat,
                (uint)width, (uint)height, 0, PixelFormat.Rgba, colorType, null);
        }
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        Renderer.GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, colorTex, 0);

        depthTex = 0;
        if (withDepth) {
            depthTex = Renderer.GL.GenTexture();
            Renderer.GL.BindTexture(TextureTarget.Texture2D, depthTex);
            unsafe {
                Renderer.GL.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Depth24Stencil8,
                    (uint)width, (uint)height, 0, PixelFormat.DepthStencil, PixelType.UnsignedInt248, null);
            }
            Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
            Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
            Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
            Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
            Renderer.GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment,
                TextureTarget.Texture2D, depthTex, 0);
        }

        var status = Renderer.GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
            Log.log($"PostProcess FBO incomplete: {status}");

        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        return fbo;
    }
    /// AO is a single scalar, so reduced-resolution AO targets are R8 — a quarter of the
    /// bandwidth of the HDR color targets they used to share.
    uint CreateAOColorFbo (int width, int height, out uint colorTex) {
        uint fbo = Renderer.GL.GenFramebuffer();
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);

        colorTex = Renderer.GL.GenTexture();
        Renderer.GL.BindTexture(TextureTarget.Texture2D, colorTex);
        unsafe {
            Renderer.GL.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8,
                (uint)width, (uint)height, 0, PixelFormat.Red, PixelType.UnsignedByte, null);
        }
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        Renderer.GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, colorTex, 0);
        Renderer.GL.DrawBuffer(GLEnum.ColorAttachment0);

        if (Renderer.GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
            Log.log("PostProcess AO FBO incomplete");

        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        return fbo;
    }

    /// Coverage-only target: R8 with bilinear taps, sharing the scene depth texture so the mask
    /// draw can reject selected pixels hidden behind other geometry.
    uint CreateMaskFbo (int width, int height, uint depthTex, out uint colorTex) {
        var gl = Renderer.GL;
        uint fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);

        colorTex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, colorTex);
        unsafe {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8,
                (uint)width, (uint)height, 0, PixelFormat.Red, PixelType.UnsignedByte, null);
        }
        /// Linear taps give the dilation pass a soft edge; the mask itself is binary.
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, colorTex, 0);
        SetDrawBuffer(fbo);

        /// The same depth texture is attached to the scene FBO as well; legal as long as both
        /// are never rendered to at the same time.
        if (depthTex != 0) {
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment,
                TextureTarget.Texture2D, depthTex, 0);
        }

        if (gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) != GLEnum.FramebufferComplete)
            Log.log("PostProcess selection mask FBO incomplete");

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        return fbo;
    }

    /// <summary>
    /// Binds the selection mask target and clears it. With <paramref name="depthTest"/> the mask
    /// is tested against the view's scene depth (Lequal, no write), so selected pixels occluded
    /// by other geometry stay out of the mask and the outline follows the visible silhouette.
    /// </summary>
    public void BeginSelectionMask (bool depthTest = true) {
        /// Lazy: the base renderer never draws a selection mask, so packaged games and
        /// secondary stacks must not pay for an extra full-resolution target every resize.
        if (_maskFbo == 0)
            _maskFbo = CreateMaskFbo(_width, _height, _sceneDepth, out _maskColor);

        var gl = Renderer.GL;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _maskFbo);
        SetDrawBuffer(_maskFbo);
        gl.Viewport(0, 0, (uint)_width, (uint)_height);
        gl.Disable(EnableCap.ScissorTest);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.StencilTest);
        gl.Disable(EnableCap.CullFace);
        gl.ColorMask(true, true, true, true);
        gl.DepthMask(true);
        gl.ClearBuffer(GLEnum.Color, 0, new float[] { 0f, 0f, 0f, 0f });

        gl.Enable(EnableCap.DepthTest);
        /// No depth writes: the scene depth is the mask's input, not its output.
        gl.DepthMask(depthTest ? false : true);
        gl.DepthFunc(depthTest ? DepthFunction.Lequal : DepthFunction.Always);
    }

    public void EndSelectionMask () {
        var gl = Renderer.GL;
        gl.DepthMask(true);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.Enable(EnableCap.DepthTest);
        gl.Enable(EnableCap.CullFace);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _sceneFbo);
        SetDrawBuffer(_sceneFbo);
    }

    /// View-space normals, written by the geometry pass into ColorAttachment1
    void AttachNormal (uint fbo, int w, int h) {
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);

        _sceneNormal = Renderer.GL.GenTexture();
        Renderer.GL.BindTexture(TextureTarget.Texture2D, _sceneNormal);
        unsafe {
            Renderer.GL.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba16f,
                (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.Float, null);
        }
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        Renderer.GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        Renderer.GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1,
            TextureTarget.Texture2D, _sceneNormal, 0);

        var status = Renderer.GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
            Log.log($"PostProcess scene FBO (normal) incomplete: {status}");

        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    /// Call before drawing the scene
    /// <summary>Scene pass writes view-space normals into ColorAttachment1 only while AO needs them.</summary>
    public bool UseNormals = true;

    public void BeginScene () {
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, _sceneFbo);
        //SetDrawBuffer(_sceneFbo);
        if (UseNormals) SetSceneDrawBuffers();
        else SetDrawBuffer(_sceneFbo);
        /// Own size, not the renderer's — a secondary stack (editor game view) may be smaller
        Renderer.GL.Viewport(0, 0, (uint)_width, (uint)_height);
        Renderer.GL.ColorMask(true, true, true, true);
        Renderer.GL.Disable(EnableCap.Blend);
        Renderer.GL.Enable(EnableCap.DepthTest);
        Renderer.GL.DepthMask(true);
        Renderer.GL.DepthFunc(DepthFunction.Less);
        Renderer.GL.Disable(EnableCap.StencilTest);
        Renderer.GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        Renderer.GL.ClearBuffer(GLEnum.Color, 1, new float[] { 0f, 0f, 0f, 0f });
    }

    /// Bind the output FBO so gizmos/text/debug draws land inside the scene texture, not the window.
    /// In direct mode the scene already tonemapped into the backbuffer and _outputFbo holds a stale
    /// frame that is never presented, so overlays must go straight to the window or they vanish
    /// (this is what made UI text disappear in packaged ray-traced builds).
    public void BindOutputForOverlay () {
        uint target = PresentDirect ? 0u : _outputFbo;
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, target);
        SetDrawBuffer(target);
        Renderer.GL.Viewport(0, 0, (uint)_width, (uint)_height);

        // Restore depth testing so overlays (gizmos, text) can depth-test against the scene
        // but don't write depth so we don't modify the copied scene depth buffer.
        //Renderer.GL.Enable(EnableCap.DepthTest);
        //Renderer.GL.DepthFunc(DepthFunction.Lequal);
        //Renderer.GL.DepthMask(false);
        //Renderer.GL.ColorMask(true, true, true, true);
    }


    public void PresentToBackbuffer () {
        Renderer.GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _outputFbo);
        Renderer.GL.ReadBuffer(GLEnum.ColorAttachment0);
        Renderer.GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, 0);
        Renderer.GL.DrawBuffer(GLEnum.Back);
        Renderer.GL.BlitFramebuffer(0, 0, _width, _height, 0, 0, Renderer.Instance.Width, Renderer.Instance.Height,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }


    /// Writes alpha = 1 across finalTargetFbo without touching RGB. Unlike BlitFramebuffer,
    /// GL.Clear respects GL.ColorMask, so this reliably scrubs whatever partial alpha
    /// transparent scene draws left behind, regardless of which path filled the target.
    void ForceOpaqueAlpha (uint targetFbo) {
        //Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, targetFbo);
        ///SetDrawBuffer(targetFbo);
        Renderer.GL.ColorMask(false, false, false, true);
        //Renderer.GL.ClearColor(0f, 0f, 0f, 1f);
        Renderer.GL.Clear(ClearBufferMask.ColorBufferBit);
        Renderer.GL.ColorMask(true, true, true, true);
        ///Renderer.GL.ClearColor(Constants.clearColor.X, Constants.clearColor.Y, Constants.clearColor.Z, 1f);
    }

    void PrepareFullscreenPass () => PrepareFullscreenPass(_width, _height);

    /// <summary>Pixel size of the target bound by the most recent fullscreen pass</summary>
    public Vector2 PassSize { get; private set; }

    /// Every fullscreen pass writes every pixel of its target, so no clear is needed here —
    /// the old per-pass clear was a full-screen 16F write per post step.
    void PrepareFullscreenPass (int width, int height) {
        Renderer.GL.Disable(EnableCap.ScissorTest);
        Renderer.GL.Disable(EnableCap.Blend);
        Renderer.GL.Disable(EnableCap.StencilTest);
        Renderer.GL.Disable(EnableCap.CullFace);
        Renderer.GL.Disable(EnableCap.DepthTest);
        Renderer.GL.ColorMask(true, true, true, true);
        Renderer.GL.DepthMask(false);
        Renderer.GL.Viewport(0, 0, (uint)width, (uint)height);
        PassSize = new Vector2(width, height);
    }

    void CopySceneColor (uint targetFbo) {
        Renderer.GL.Disable(EnableCap.ScissorTest);
        Renderer.GL.Disable(EnableCap.Blend);
        Renderer.GL.Disable(EnableCap.StencilTest);
        Renderer.GL.Disable(EnableCap.CullFace);
        Renderer.GL.Disable(EnableCap.DepthTest);
        Renderer.GL.ColorMask(true, true, true, true);
        Renderer.GL.DepthMask(false);

        Renderer.GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _sceneFbo);
        Renderer.GL.ReadBuffer(GLEnum.ColorAttachment0);
        Renderer.GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, targetFbo);
        SetDrawBuffer(targetFbo);
        Renderer.GL.BlitFramebuffer(
            0, 0, _width, _height,
            0, 0, _width, _height,
            ClearBufferMask.ColorBufferBit,
            BlitFramebufferFilter.Nearest);
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, targetFbo);
    }
    void CopySceneDepth (uint targetFbo) {
        Renderer.GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _sceneFbo);
        Renderer.GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, targetFbo);
        SetDrawBuffer(targetFbo);
        Renderer.GL.BlitFramebuffer(
            0, 0, _width, _height,
            0, 0, _width, _height,
            ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit,
            BlitFramebufferFilter.Nearest);
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, targetFbo);
    }


    static void SetDrawBuffer (uint fbo) {
        Renderer.GL.DrawBuffer(fbo == 0 ? GLEnum.Back : GLEnum.ColorAttachment0);
    }

    /// Scene pass writes color (0) and view-space normal (1)
    void SetSceneDrawBuffers () {
        Renderer.GL.DrawBuffers(new GLEnum[] { GLEnum.ColorAttachment0, GLEnum.ColorAttachment1 });
    }
    /// Call after the opaque pass. Shaders that don't write the normal output
    /// (transparents, sky, debug lines) would otherwise leave undefined values in attachment 1
    public void EndNormalOutput () => SetDrawBuffer(_sceneFbo);
    //public void EndNormalOutput () => Renderer.GL.DrawBuffers(new GLEnum[] { GLEnum.ColorAttachment0 });


    void DeleteTargets () {
        DeleteFramebuffer(_maskFbo);
        DeleteTexture(_maskColor);
        _maskFbo = 0;
        _maskColor = 0;

        DeleteFramebuffer(_sceneFbo);
        DeleteTexture(_sceneColor);
        DeleteTexture(_sceneDepth);

        for (int i = 0; i < 3; i++) {
            DeleteFramebuffer(_pingFbo[i]);
            DeleteTexture(_pingColor[i]);
            _pingFbo[i] = 0;
            _pingColor[i] = 0;
        }

        for (int i = 0; i < 2; i++) {
            DeleteFramebuffer(_aoFbo[i]);
            DeleteTexture(_aoColor[i]);
            _aoFbo[i] = 0;
            _aoColor[i] = 0;
        }
        _aoScale = 0;
        _aoResult = 0;

        for (int i = 0; i < 2; i++) {
            DeleteFramebuffer(_bloomFbo[i]);
            DeleteTexture(_bloomColor[i]);
            _bloomFbo[i] = 0;
            _bloomColor[i] = 0;
        }
        _bloomScale = 0;
        _bloomResult = 0;

        DeleteFramebuffer(_outputFbo);
        DeleteTexture(_outputColor);
        DeleteTexture(_outputDepth);
        DeleteTexture(_sceneNormal);
        DeleteTexture(_pingDepth0);
        DeleteTexture(_pingDepth1);
        DeleteTexture(_pingDepth2);

        _sceneFbo = 0;
        _sceneColor = 0;
        _sceneDepth = 0;
        _sceneNormal = 0;
        _outputFbo = 0;
        _outputColor = 0;
        _outputDepth = 0;
        _pingDepth0 = 0;
        _pingDepth1 = 0;
        _pingDepth2 = 0;
    }

    static void DeleteFramebuffer (uint id) {
        if (id != 0) Renderer.GL.DeleteFramebuffer(id);
    }

    static void DeleteTexture (uint id) {
        if (id != 0) Renderer.GL.DeleteTexture(id);
    }

    static void DeleteRenderbuffer (uint id) {
        if (id != 0) Renderer.GL.DeleteRenderbuffer(id);
    }

    public void DebugReadDepth (uint fbo, int x, int y) {
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        float depth = 0f;
        unsafe {
            Renderer.GL.ReadPixels(x, y, 1, 1, PixelFormat.DepthComponent, PixelType.Float, &depth);
        }
        Log.log($"depth@({x},{y}) fbo={fbo}: {depth}");
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }


    public void Dispose () {
        DeleteTargets();
        if (QuadVAO != 0) {
            Renderer.GL.DeleteVertexArray(QuadVAO);
            QuadVAO = 0;
        }
    }

}
