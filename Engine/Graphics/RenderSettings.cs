namespace Engine.Graphics;

/// <summary>
/// Scene view renderer. <see cref="Raster"/> is the physically based forward renderer;
/// <see cref="RayTraced"/> swaps the scene pass for the analytic tracer (Graphics tab ->
/// Ray tracing); <see cref="Ambient"/> is the stylized smooth-lighting view — flat, soft,
/// Minecraft-like lighting with no specular and no shadow maps.
/// </summary>
public enum RenderMode {
    Raster,
    RayTraced,
    Ambient,
}

/// <summary>
/// Runtime renderer quality knobs. Lives on <see cref="Renderer.Settings"/> and is drawn by the
/// editor's Graphics tab. Every option here trades GPU cost for image quality, so the defaults
/// are the fast path and the high-quality path is one click away.
/// </summary>
public class RenderSettings {

    [InspectorName("Shadows")]
    public bool Shadows = true;

    [InspectorName("Shadow resolution")]
    [Range(1024, 4096)]
    [ChangeStep(1024)]
    public int ShadowResolution = 2048;

    [InspectorName("Point shadows")]
    public bool PointShadows = true;

    [InspectorName("Ambient occlusion")]
    public bool SSAO = true;

    [InspectorName("AO resolution")]
    [Range(1, 4)]
    [ChangeStep(1)]
    public int SsaoDownscale = 2;

    [InspectorName("AO samples")]
    [Range(8, 64)]
    [ChangeStep(8)]
    public int AOSamples = 16;

    /// <summary>Controlled from the Graphics tab's post-processing list, so it is not in the object dump.</summary>
    [Hide]
    public bool FXAA = true;

    /// <summary>Controlled from the Graphics tab's post-processing list.</summary>
    [Hide]
    public bool Bloom = true;

    /// <summary>Luminance where the glow starts; below it surfaces do not glow at all.</summary>
    [Hide]
    public float BloomThreshold = 1.15f;

    /// <summary>Soft transition width below the threshold (fraction of it), so the glow has no hard edge.</summary>
    [Hide]
    public float BloomKnee = 0.6f;

    /// <summary>How much of the blurred glow is added back in the tonemap pass.</summary>
    [Hide]
    public float BloomIntensity = 0.7f;

    /// <summary>Halo spread: Gaussian tap spacing in bloom-buffer texels.</summary>
    [Hide]
    public float BloomRadius = 2f;

    /// <summary>Bloom buffer downscale: 2 = half resolution (sharp), 8 = eighth (cheap, soft).</summary>
    [Hide]
    public int BloomResolution = 4;

    /// <summary>Taps per side in the separable Gaussian blur. More taps = wider, smoother halo.</summary>
    [Hide]
    public int BloomSamples = 4;

    /// <summary>How many H/V blur passes run; each pass doubles the halo spread.</summary>
    [Hide]
    public int BloomBlurPasses = 2;

    /// <summary>
    /// Scene renderer. Ray traced mode approximates meshes by their primitive shape
    /// (sphere/box/cylinder/torus/plane), so it is demo quality, not a BVH over the real
    /// triangles; ambient mode is the stylized smooth-lighting view.
    /// </summary>
    [InspectorName("Render mode")]
    public RenderMode Mode = RenderMode.Raster;

    /// <summary>
    /// Material asset drawn as the fullscreen sky (procedural/cloud skyboxes). Empty keeps the
    /// texture/HDR sky. The asset still contributes reflections and ambient light, so a custom
    /// sky changes the look of the horizon without relighting the scene.
    /// </summary>
    [Hide]
    public string SkyboxMaterialPath = "";

    /// <summary>
    /// Graphics API to start with; applies on the next launch (the device is chosen before the
    /// settings file is loaded). Overridable per launch with <c>-vulkan</c> / <c>-opengl</c> or
    /// <c>ENGINE_BACKEND</c>. The editor's ImGui UI is OpenGL-only, so an editor launch always
    /// falls back to OpenGL; packaged builds default to Vulkan.
    /// </summary>
    [InspectorName("Graphics API (next launch)")]
    public GraphicsApi Backend = GraphicsApi.OpenGL;

    [InspectorName("RT resolution")]
    [Range(0.25f, 1f)]
    [ChangeStep(0.25f)]
    public float RTScale = 0.5f;

    [InspectorName("RT bounces")]
    [Range(1, 4)]
    [ChangeStep(1)]
    public int RTBounces = 2;

    [InspectorName("RT samples")]
    [Range(1, 4)]
    [ChangeStep(1)]
    public int RTSamples = 1;

    /// <summary>
    /// Keeps a full raster render underneath the traced image. Rays that miss every proxy
    /// take the raster pixel, so unsupported/uncaptured geometry shows the normal renderer
    /// instead of the black background. Costs one extra raster scene pass.
    /// </summary>
    [InspectorName("RT raster fallback")]
    public bool RTRasterFallback = false;

    public RenderSettings () => ApplyEnvironmentOverrides();

    /// <summary>
    /// Instrumentation hook for the unattended benchmark: ENGINE_QUALITY=fast switches to the
    /// low-cost preset, and the individual ENGINE_* flags override any single setting.
    /// Also runs after the editor restores saved settings, so the environment wins over the file.
    /// </summary>
    public void ApplyEnvironmentOverrides () {
        if (Environment.GetEnvironmentVariable("ENGINE_QUALITY") is "fast") {
            ShadowResolution = 1024;
            PointShadows = false;
            SsaoDownscale = 4;
            AOSamples = 8;
            FXAA = false;
        }
        if (Environment.GetEnvironmentVariable("ENGINE_NOSUN") is "1") Shadows = false;
        if (Environment.GetEnvironmentVariable("ENGINE_POINTSHADOWS") is "1" or "true") PointShadows = true;
        if (Environment.GetEnvironmentVariable("ENGINE_NOPOINT") is "1") PointShadows = false;
        if (Environment.GetEnvironmentVariable("ENGINE_NOAO") is "1") SSAO = false;
        if (Environment.GetEnvironmentVariable("ENGINE_NOFXAA") is "1") FXAA = false;
        if (Environment.GetEnvironmentVariable("ENGINE_NOBLOOM") is "1") Bloom = false;
        if (float.TryParse(Environment.GetEnvironmentVariable("ENGINE_BLOOM_INTENSITY"), out float bloomIntensity))
            BloomIntensity = Math.Clamp(bloomIntensity, 0f, 3f);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_BLOOM_RES"), out int bloomRes)) BloomResolution = Math.Clamp(bloomRes, 2, 8);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_BLOOM_SAMPLES"), out int bloomSamples)) BloomSamples = Math.Clamp(bloomSamples, 1, 8);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_BLOOM_PASSES"), out int bloomPasses)) BloomBlurPasses = Math.Clamp(bloomPasses, 1, 4);
        if (Environment.GetEnvironmentVariable("ENGINE_RT") is "1") Mode = RenderMode.RayTraced;
        switch (Environment.GetEnvironmentVariable("ENGINE_RM")?.ToLowerInvariant()) {
            case "raster": Mode = RenderMode.Raster; break;
            case "rt" or "raytraced": Mode = RenderMode.RayTraced; break;
            case "ambient": Mode = RenderMode.Ambient; break;
        }
        if (float.TryParse(Environment.GetEnvironmentVariable("ENGINE_RT_SCALE"), out float rtScale)) RTScale = Math.Clamp(rtScale, 0.25f, 1f);
        if (Environment.GetEnvironmentVariable("ENGINE_RT_FALLBACK") is "1") RTRasterFallback = true;
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_AO_SCALE"), out int aoScale)) SsaoDownscale = Math.Clamp(aoScale, 1, 4);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_AO_SAMPLES"), out int aoSamples)) AOSamples = Math.Clamp(aoSamples, 4, 128);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_SHADOW"), out int shadow)) ShadowResolution = Math.Clamp(shadow, 256, 8192);
        if (Environment.GetEnvironmentVariable("ENGINE_SKYBOX_MATERIAL") is { Length: > 0 } skyMaterial)
            SkyboxMaterialPath = skyMaterial;
    }

}
