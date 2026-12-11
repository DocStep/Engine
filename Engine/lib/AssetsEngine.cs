using Engine.Graphics;
using static Engine.Graphics.Shader;

namespace Engine;


public class AssetsEngine : Singleton<AssetsEngine> {
    static AssetsEngine () {
        Engine.Instance.de_Closing += OnClosing;

        //Shader.StatsReset();

        //_sh_Lit = new Shader(Assets.LoadText("src/Shaders/Lit_Vertex.shader"), Assets.LoadText("src/Shaders/Lit_Fragment.shader"), "Lit");
        _sh_Lit_Instanced = new Shader("src/Shaders/Lit_Vertex.shader", "src/Shaders/Lit3_Fragment.shader", "Lit", isLit: true);
        SaveBuiltin(_sh_Lit_Instanced, "src/Shaders/Lit.shader");
        ///
        _sh_Ambient = new Shader("src/Shaders/Lit_Vertex.shader", "src/Shaders/Ambient_Fragment.shader", "Ambient", isLit: true);
        SaveBuiltin(_sh_Ambient, "src/Shaders/Ambient.shader");
        ///
        _sh_Unlit = new Shader("src/Shaders/Unlit_Vertex.shader", "src/Shaders/Unlit_Fragment.shader", "Unlit", isLit: false);
        SaveBuiltin(_sh_Unlit, "src/Shaders/Unlit.shader");
        ///
        /// Default transparent unlit program: the missing member of the standard set
        /// (lit / unlit / skybox / UI). Texture-capable and view-normal aware, so it works
        /// for glass panes, cards and decals without hand-authoring a shader.
        /// The authoring files live in the project; a checkout that predates them (or a
        /// packaged build without them) still starts by compiling the embedded copy.
        bool unlitTransparentSources = File.Exists(Dirs.ResolveAssetPath("src/Shaders/Unlit_Tex_Vertex.shader"))
            && File.Exists(Dirs.ResolveAssetPath("src/Shaders/UnlitTransparent_Fragment.shader"));
        if (unlitTransparentSources) {
            _sh_UnlitTransparent = new Shader("src/Shaders/Unlit_Tex_Vertex.shader",
                "src/Shaders/UnlitTransparent_Fragment.shader", "UnlitTransparent", isLit: false);
            SaveBuiltin(_sh_UnlitTransparent, "src/Shaders/UnlitTransparent.shader");
        } else {
            _sh_UnlitTransparent = new Shader(UnlitTransparentVertexSource, UnlitTransparentFragmentSource,
                "UnlitTransparent", isLit: false, fromSource: true);
        }
        ///
        _sh_Unlit_Instanced = new Shader("src/Shaders/Unlit_Instanced_Vertex.shader", 
            "src/Shaders/Unlit_Fragment.shader", "Unlit_Instanced", isLit: false);
        SaveBuiltin(_sh_Unlit_Instanced, "src/Shaders/Unlit_Instanced.shader");
        ///
        _sh_UI = new Shader("src/Shaders/UI_Vertex.shader", "src/Shaders/UI_Fragment.shader", "UI", isLit: false);
        SaveBuiltin(_sh_UI, "src/Shaders/UI.shader");


        _mat_Lit = new Material(_sh_Lit_Instanced) { Name = "Lit", };
        _mat_Lit.SetVector3(uColor, Constants.white);
        SaveBuiltin(_mat_Lit, "src/Materials/Lit.mat");
        ///
        _mat_Unlit = new Material(_sh_Unlit) { Name = "Unlit", };
        _mat_Unlit.SetVector3(uColor, Constants.white);
        SaveBuiltin(_mat_Unlit, "src/Materials/Unlit.mat");
        ///
        _mat_UnlitTransparent = new Material(_sh_UnlitTransparent) {
            Name = "UnlitTransparent",
            Pass = RenderPass.Transparent,
            DepthWrite = false,
        };
        _mat_UnlitTransparent.SetVector3(uColor, Constants.white);
        _mat_UnlitTransparent.SetFloat("uAlpha", 0.5f);
        /// Only persist the asset when it references real source files; otherwise its
        /// serialized shader would carry empty source paths and fail to load next run.
        if (unlitTransparentSources)
            SaveBuiltin(_mat_UnlitTransparent, "src/Materials/UnlitTransparent.mat");
        ///
        _mat_UI = new Graphics.UI.MaterialUI(_sh_UI) { Name = "UI", };
        SaveBuiltin(_mat_UI, "src/Materials/UI.mat");

        _sh_Skybox = new Shader("src/Shaders/Skybox_Vertex.shader",
            "src/Shaders/Skybox_Fragment.shader", "Skybox", isLit: false);
        SaveBuiltin(_sh_Skybox, "src/Shaders/Skybox.shader");
        _sh_IBLPrefilter = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader",
            "src/Shaders/IBLPrefilter_Fragment.shader", "IBLPrefilter", isLit: false);
        _tex_Skybox = Texture.LoadImage("src/Textures/autumn_field_puresky_2k.jpg", srgb: true, flipY: true, mips: true, mirrorX: true);
        //_hdr_Skybox = Assets.Load<HdrTexture>("src/Textures/HDR/autumn_field_puresky_4k.hdr")!;
        //_hdr_Skybox = Assets.Load<HdrTexture>("src/Textures/HDR/qwantani_dusk_2_puresky_4k.hdr");
        //_hdr_Skybox = Assets.Load<HdrTexture>("src/Textures/HDR/rogland_clear_night_4k.hdr");
        //_hdr_Skybox = Assets.Load<HdrTexture>("src/Textures/HDR/grasslands_sunset_4k.hdr");
        //_hdr_Skybox = Assets.Load<HdrTexture>("src/Textures/HDR/overcast_soil_puresky_4k.hdr");
        //_hdr_Skybox.Exposure = 0.5f;
        //_hdr_Skybox.Save("src/Textures/HDR/Skybox.hdrf");
        _mat_Skybox = new MaterialSkybox(_sh_Skybox);
        SaveBuiltin(_mat_Skybox, "src/Materials/Skybox.mat");
        _mat_SkyboxHdr = new MaterialSkybox(_sh_Skybox);
        SaveBuiltin(_mat_SkyboxHdr, "src/Materials/SkyboxHdr.mat");

        _sh_Reflection = new Shader("src/Shaders/Lit_Vertex.shader", 
            "src/Shaders/Reflection_Fragment.shader", "Reflection", isLit: false);
        SaveBuiltin(_sh_Reflection, "src/Shaders/Reflection.shader");
        _mat_Reflection = new Material(_sh_Reflection);
        SaveBuiltin(_mat_Reflection, "src/Materials/Reflection.mat");
        ///
        _sh_ShadowDepth = new Shader("src/Shaders/ShadowDepth_Vertex.shader", 
            "src/Shaders/ShadowDepth_Fragment.shader", "ShadowDepth", isLit: false);
        SaveBuiltin(_sh_ShadowDepth, "src/Shaders/ShadowDepth.shader");
        _mat_ShadowDepth = new Material(_sh_ShadowDepth);
        SaveBuiltin(_mat_ShadowDepth, "src/Materials/ShadowDepth.mat");
        ///
        _sh_PointShadowDepth = new Shader("src/Shaders/PointShadowDepth_Vertex.shader", 
            "src/Shaders/PointShadowDepth_Fragment.shader", "PointShadowDepth", isLit: false);
        SaveBuiltin(_sh_PointShadowDepth, "src/Shaders/PointShadowDepth.shader");
        _mat_PointShadowDepth = new Material(_sh_PointShadowDepth);
        SaveBuiltin(_mat_PointShadowDepth, "src/Materials/PointShadowDepth.mat");

        _mesh_Cube = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Cube.fbx"))!;
        _mesh_Sphere = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Sphere.fbx"))!;
        _mesh_Capsule = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Capsule.fbx"))!;
        _mesh_Plane = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Plane.fbx"))!;
        _mesh_PlaneQuad = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "PlaneQuad.fbx"))!;
        _mesh_Cylinder = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Cylinder.fbx"))!;
        _mesh_Cone = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Cone.fbx"))!;

        _sh_Text = new Shader("src/Shaders/UI/Text_Vertex.shader", "src/Shaders/UI/Text_Fragment.shader", "Text");
        SaveBuiltin(_sh_Text, "src/Shaders/UI/Text.shader");
        _mat_Text = new Material(_sh_Text);
        _mat_Text.SetInt(Shader.uTexture, 0);
        _mat_Text.SetVector3(uColor, Constants.textRendererColor);
        SaveBuiltin(_mat_Text, "src/Materials/UI/Text.mat");
        _font_Futura = File.ReadAllBytes(Dirs.ResolveAssetPath("src/Fonts/FuturaCyrillicMedium.ttf"));

        /// Editor
        _mat_Smooth = new Material(_mat_Lit) { Name = "Smooth", };
        _mat_Smooth.SetFloat(uSmoothness, 1);
        SaveBuiltin(_mat_Smooth, "src/Materials/Smooth.mat");
        ///
        _mat_Matt = new Material(_mat_Lit) { Name = "Matt", };
        _mat_Matt.SetFloat(uSmoothness, 0);
        SaveBuiltin(_mat_Matt, "src/Materials/Matt.mat");
        ///
        _mat_Metallic = new Material(_mat_Lit) { Name = "Metallic", };
        _mat_Metallic.SetVector3(uColor, Constants.gray);
        _mat_Metallic.SetFloat(uMetallic, 1);
        SaveBuiltin(_mat_Metallic, "src/Materials/Metallic.mat");
        ///
        _mat_MaterialPreview = new Material(_mat_Lit) { Name = "Material_Preview", };
        _mat_MaterialPreview.SetVector3(uColor, Constants.white);
        _mat_MaterialPreview.SetFloat(uSmoothness, 1);
        _mat_MaterialPreview.SetFloat(uMetallic, 1);
        SaveBuiltin(_mat_MaterialPreview, "src/Materials/Material_Preview.mat");
        ///
        _mat_LitWhite = new Material(_sh_Lit_Instanced) { Name = "Lit_White", };
        _mat_LitWhite.SetVector3(uColor, Constants.white);
        SaveBuiltin(_mat_LitWhite, "src/Materials/Lit_White.mat");
        ///
        _mat_LitBlack = new Material(_sh_Lit_Instanced) { Name = "Lit_Black", };
        _mat_LitBlack.SetVector3(uColor, Constants.black);
        SaveBuiltin(_mat_LitBlack, "src/Materials/Lit_Black.mat");
        ///
        _mat_LitGray = new Material(_sh_Lit_Instanced) { Name = "Lit_Gray", };
        _mat_LitGray.SetVector3(uColor, Constants.gray);
        SaveBuiltin(_mat_LitGray, "src/Materials/Lit_Gray.mat");
        ///
        _mat_LitRed = new Material(_sh_Lit_Instanced) { Name = "Lit_Red", };
        _mat_LitRed.SetVector3(uColor, Constants.red);
        SaveBuiltin(_mat_LitRed, "src/Materials/Lit_Red.mat");
        ///
        _mat_LitGreen = new Material(_sh_Lit_Instanced) { Name = "Lit_Green", };
        _mat_LitGreen.SetVector3(uColor, Constants.green);
        SaveBuiltin(_mat_LitGreen, "src/Materials/Lit_Green.mat");
        ///
        _mat_LitBlue = new Material(_sh_Lit_Instanced) { Name = "Lit_Blue", };
        _mat_LitBlue.SetVector3(uColor, Constants.blue);
        SaveBuiltin(_mat_LitBlue, "src/Materials/Lit_Blue.mat");

        _mesh_Torus = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Torus.fbx"))!;
        _mesh_Suzanne = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "Suzanne.fbx"))!;
        _mesh_SuzanneHighRes = Assets.Load<Mesh>(Path.Combine(Dirs.Models, "SuzanneHighRes.fbx"))!;

        /// Post-Process Effects
        _sh_Tonemap = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/Tonemap_Fragment.shader", "Tonemap");
        SaveBuiltin(_sh_Tonemap, "src/Shaders/Tonemap.shader");
        _mat_Tonemap = new Material(_sh_Tonemap);
        SaveBuiltin(_mat_Tonemap, "src/Materials/Tonemap.mat");

        _sh_Depth = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/Depth_Fragment.shader", "Depth");
        SaveBuiltin(_sh_Depth, "src/Shaders/Depth.shader");
        _mat_Depth = new Material(_sh_Depth);
        SaveBuiltin(_mat_Depth, "src/Materials/Depth.mat");

        _sh_Grayscale = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/Grayscale_Fragment.shader", "Grayscale");
        SaveBuiltin(_sh_Grayscale, "src/Shaders/Grayscale.shader");
        _mat_Grayscale = new Material(_sh_Grayscale);
        SaveBuiltin(_mat_Grayscale, "src/Materials/Grayscale.mat");

        _sh_Fxaa = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/Fxaa_Fragment.shader", "FXAA");
        SaveBuiltin(_sh_Fxaa, "src/Shaders/Fxaa.shader");
        _mat_Fxaa = new MaterialFxaa(_sh_Fxaa);
        SaveBuiltin(_mat_Fxaa, "src/Materials/Fxaa.mat");

        _sh_SSAO = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/SSAO_Fragment.shader", "SSAO");
        SaveBuiltin(_sh_SSAO, "src/Shaders/SSAO.shader");
        _mat_SSAO = new MaterialSSAO(_sh_SSAO);
        SaveBuiltin(_mat_SSAO, "src/Materials/SSAO.mat");

        _sh_SSAO_Blur = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/SSAO_Blur_Fragment.shader", "SSAO_Blur");
        SaveBuiltin(_sh_SSAO_Blur, "src/Shaders/SSAO_Blur.shader");
        _mat_SSAO_Blur = new MaterialSSAOBlur(_sh_SSAO_Blur);
        SaveBuiltin(_mat_SSAO_Blur, "src/Materials/SSAO_Blur.mat");

        _sh_SSAO_Composite = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader",
            "src/Shaders/PostProcessing/SSAO_Composite_Fragment.shader", "SSAO_Composite");
        SaveBuiltin(_sh_SSAO_Composite, "src/Shaders/SSAO_Composite.shader");
        _mat_SSAO_Composite = new MaterialSSAOComposite(_sh_SSAO_Composite);
        SaveBuiltin(_mat_SSAO_Composite, "src/Materials/SSAO_Composite.mat");

        /// Bloom: threshold + downsample, then two separable blur iterations. Emissive
        /// surfaces (core glow, lava, lamp bulbs) light up instead of reading as flat color.
        _sh_BloomPrefilter = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader",
            "src/Shaders/PostProcessing/Bloom_Prefilter_Fragment.shader", "Bloom_Prefilter", isLit: false);
        SaveBuiltin(_sh_BloomPrefilter, "src/Shaders/Bloom_Prefilter.shader");
        _mat_BloomPrefilter = new MaterialBloomPrefilter(_sh_BloomPrefilter) { Name = "Bloom_Prefilter", };
        /// Luminance above 1.0 glows: tonemapped-white UI and sunlit diffuse stay clean,
        /// emissive materials (uEmissive > 1) bloom.
        _mat_BloomPrefilter.SetFloat("uThreshold", 1.15f);
        _mat_BloomPrefilter.SetFloat("uKnee", 0.6f);
        SaveBuiltin(_mat_BloomPrefilter, "src/Materials/Bloom_Prefilter.mat");

        _sh_BloomBlur = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader",
            "src/Shaders/PostProcessing/Bloom_Blur_Fragment.shader", "Bloom_Blur", isLit: false);
        SaveBuiltin(_sh_BloomBlur, "src/Shaders/Bloom_Blur.shader");
        _mat_BloomBlurH = new MaterialBloomBlur(_sh_BloomBlur) { Name = "Bloom_Blur_H", direction = new Vector2(1f, 0f), };
        SaveBuiltin(_mat_BloomBlurH, "src/Materials/Bloom_Blur_H.mat");
        _mat_BloomBlurV = new MaterialBloomBlur(_sh_BloomBlur) { Name = "Bloom_Blur_V", direction = new Vector2(0f, 1f), };
        SaveBuiltin(_mat_BloomBlurV, "src/Materials/Bloom_Blur_V.mat");

        _sh_Vignette = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/Vignette_Fragment.shader", "Vignette");
        SaveBuiltin(_sh_Vignette, "src/Shaders/Vignette.shader");
        _mat_Vignette = new Material(_sh_Vignette);
        _mat_Vignette.SetFloat("uVignetteIntensity", 0.5f);
        _mat_Vignette.SetFloat("uVignetteRadius", 0.35f);
        _mat_Vignette.SetFloat("uVignetteSoftness", 1f);
        _mat_Vignette.SetVector3("uVignetteColor", Vector3.Zero);
        SaveBuiltin(_mat_Vignette, "src/Materials/Vignette.mat");

        _sh_CameraFocus = new Shader("src/Shaders/PostProcessing/Fullscreen_Vertex.shader", 
            "src/Shaders/PostProcessing/CameraFocus_Fragment.shader", "CameraFocus");
        SaveBuiltin(_sh_CameraFocus, "src/Shaders/CameraFocus.shader");
        _mat_CameraFocus = new MaterialCameraFocus(_sh_CameraFocus);
        _mat_CameraFocus.SetInt(Shader.uDepth, 1);
        //_mat_CameraFocus.SetFloat("uNear", Renderer.Instance.Camera.PlaneNear);
        //_mat_CameraFocus.SetFloat("uFar", Renderer.Instance.Camera.PlaneFar);
        _mat_CameraFocus.SetFloat("uFocusDistance", 10f);
        _mat_CameraFocus.SetFloat("uFocusRange", 5f);
        _mat_CameraFocus.SetFloat("uBokehRadius", 3f);
        //_mat_CameraFocus.SetVector2("uTexelSize", new Vector2(1f/Renderer.Instance.Width, 1f/Renderer.Instance.Height));
        SaveBuiltin(_mat_CameraFocus, "src/Materials/CameraFocus.mat");

        _tex_Test = Texture.Load("src/Textures/RGBA_Test.png");
        _tex_Black = Texture.Load("src/Textures/Black.png");
        _tex_White = Texture.Load("src/Textures/White.png");
    }

    /// Embedded copy of <c>src/Shaders/Unlit_Tex_Vertex.shader</c>, used only when the project
    /// has no such file. Keeps the standard material set usable in any checkout and in packaged
    /// builds, and means a missing project file can never take down the static constructor.
    private const string UnlitTransparentVertexSource = """
        #version 330 core
        layout (location = 0) in vec3 aPosition;
        layout (location = 2) in vec2 aUV;
        uniform mat4 uModel;
        uniform mat4 uView;
        uniform mat4 uProjection;
        out vec3 vWorldPos;
        out vec2 vUV;
        void main () {
            vWorldPos = (uModel * vec4(aPosition, 1.0)).xyz;
            vUV = aUV;
            gl_Position = uProjection * uView * uModel * vec4(aPosition, 1.0);
        }
        """;

    /// Embedded copy of <c>src/Shaders/UnlitTransparent_Fragment.shader</c>.
    private const string UnlitTransparentFragmentSource = """
        #version 330 core
        in vec3 vWorldPos;
        in vec2 vUV;
        uniform sampler2D uTexture;
        uniform int uHasTexture = 0;
        uniform vec3 uColor = vec3(1.0);
        uniform float uAlpha = 0.5;
        layout (location = 0) out vec4 FragColor;
        layout (location = 1) out vec3 FragNormal;
        void main () {
            vec4 texel = uHasTexture == 1 ? texture(uTexture, vUV) : vec4(1.0);
            FragColor = vec4(uColor*texel.rgb, texel.a*uAlpha);
            FragNormal = vec3(0.0, 0.0, 1.0);
        }
        """;

    /// Built-in shaders/materials are generated defaults, not authoritative copies. They are
    /// written only when missing: re-saving every launch silently overwrote project edits to
    /// these files. Path is still assigned so references to built-ins stay path-based.
    private static void SaveBuiltin (IAsset asset, string path) {
        asset.Path = path;
        if (File.Exists(Dirs.ResolveAssetWritePath(path))) return;
        asset.Save(path);
    }


    /// Main
    public readonly static Shader _sh_Lit_Instanced = null!;
    /// Stylized smooth-lighting program used by RenderMode.Ambient as a lit-material override.
    public readonly static Shader _sh_Ambient = null!;
    public readonly static Shader _sh_Unlit = null!;
    public readonly static Shader _sh_UnlitTransparent = null!;
    public readonly static Shader _sh_Unlit_Instanced = null!;
    public readonly static Shader _sh_UI = null!;

    public readonly static Material _mat_Lit = null!;
    public readonly static Material _mat_Unlit = null!;
    public readonly static Material _mat_UnlitTransparent = null!;
    public readonly static Graphics.UI.MaterialUI _mat_UI = null!;

    public readonly static Shader _sh_Skybox = null!;
    public readonly static Shader _sh_IBLPrefilter = null!;
    public readonly static Material _mat_Skybox = null!;
    public readonly static Material _mat_SkyboxHdr = null!;
    public readonly static Texture? _tex_Skybox = null;
    public readonly static HdrTexture? _hdr_Skybox = null;

    public readonly static Shader _sh_Reflection = null!;
    public readonly static Material _mat_Reflection = null!;

    public readonly static Shader _sh_ShadowDepth = null!;
    public readonly static Material _mat_ShadowDepth = null!;

    public readonly static Shader _sh_PointShadowDepth = null!;
    public readonly static Material _mat_PointShadowDepth = null!;
    
    public readonly static Mesh _mesh_Cube = null!;
    public readonly static Mesh _mesh_Sphere = null!;
    public readonly static Mesh _mesh_Capsule = null!;
    public readonly static Mesh _mesh_Plane = null!;
    public readonly static Mesh _mesh_PlaneQuad = null!;
    public readonly static Mesh _mesh_Cylinder = null!;
    public readonly static Mesh _mesh_Cone = null!;

    public readonly static Shader _sh_Text = null!;
    public readonly static Material _mat_Text = null!;
    public readonly static byte[] _font_Futura = null!;

    /// Post-Process Effects
    public readonly static Shader _sh_Tonemap = null!;
    public readonly static Material _mat_Tonemap = null!;
    public readonly static Shader _sh_Depth = null!;
    public readonly static Material _mat_Depth = null!;
    public readonly static Shader _sh_Grayscale = null!;
    public readonly static Material _mat_Grayscale = null!;
    public readonly static Shader _sh_Fxaa = null!;
    public readonly static Material _mat_Fxaa = null!;
    public readonly static Shader _sh_SSAO = null!;
    public readonly static Material _mat_SSAO = null!;
    public readonly static Shader _sh_SSAO_Blur = null!;
    public readonly static Material _mat_SSAO_Blur = null!;
    public readonly static Shader _sh_SSAO_Composite = null!;
    public readonly static Material _mat_SSAO_Composite = null!;
    public readonly static Shader _sh_BloomPrefilter = null!;
    public readonly static Material _mat_BloomPrefilter = null!;
    public readonly static Shader _sh_BloomBlur = null!;
    public readonly static MaterialBloomBlur _mat_BloomBlurH = null!;
    public readonly static MaterialBloomBlur _mat_BloomBlurV = null!;
    public readonly static Shader _sh_Vignette = null!;
    public readonly static Material _mat_Vignette = null!;
    public readonly static Shader _sh_CameraFocus = null!;
    public readonly static Material _mat_CameraFocus = null!;


    public readonly static Texture _tex_Test = null!;
    public readonly static Texture _tex_Black = null!;
    public readonly static Texture _tex_White = null!;


    public readonly static Mesh _mesh_Torus = null!;
    public readonly static Mesh _mesh_Suzanne = null!;
    public readonly static Mesh _mesh_SuzanneHighRes = null!;


    /// Template
    public readonly static Material _mat_Smooth = null!;
    public readonly static Material _mat_Matt = null!;
    public readonly static Material _mat_Metallic = null!;
    public readonly static Material _mat_MaterialPreview = null!;
    public readonly static Material _mat_LitWhite = null!;
    public readonly static Material _mat_LitBlack = null!;
    public readonly static Material _mat_LitGray = null!;
    public readonly static Material _mat_LitRed = null!;
    public readonly static Material _mat_LitGreen = null!;
    public readonly static Material _mat_LitBlue = null!;



    internal static void OnClosing () {
        _mesh_Cube.Dispose();
        _mesh_Sphere.Dispose();
        _mesh_Capsule.Dispose();
        _mesh_Plane.Dispose();
        _mesh_PlaneQuad.Dispose();
        _mesh_Cylinder.Dispose();
        _mesh_Cone.Dispose();

        _sh_Lit_Instanced.Dispose();
        _sh_Ambient.Dispose();
        _sh_Unlit.Dispose();
        _sh_Depth.Dispose();
        _sh_Grayscale.Dispose();
        _sh_Fxaa.Dispose();

        _sh_Depth.Dispose();
        _sh_Grayscale.Dispose();
        _sh_Fxaa.Dispose();
        _sh_SSAO.Dispose();
        _sh_SSAO_Blur.Dispose();
        _sh_SSAO_Composite.Dispose();
        _sh_BloomPrefilter.Dispose();
        _sh_BloomBlur.Dispose();
        _sh_CameraFocus.Dispose();

        _sh_Skybox.Dispose();
        _hdr_Skybox?.Dispose();
    }

}
