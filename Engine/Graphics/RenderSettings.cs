namespace Engine.Graphics;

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
    public bool PointShadows = false;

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

    [InspectorName("FXAA")]
    public bool FXAA = true;

    /// <summary>
    /// Replaces the raster scene view with the analytic ray tracer. Meshes are approximated by
    /// their primitive shape (sphere/box/cylinder/torus/plane), so this is a demo-quality mode,
    /// not a BVH over the real triangles.
    /// </summary>
    [InspectorName("Ray tracing")]
    public bool RayTracing = false;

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
        if (Environment.GetEnvironmentVariable("ENGINE_NOPOINT") is "1") PointShadows = false;
        if (Environment.GetEnvironmentVariable("ENGINE_NOAO") is "1") SSAO = false;
        if (Environment.GetEnvironmentVariable("ENGINE_NOFXAA") is "1") FXAA = false;
        if (Environment.GetEnvironmentVariable("ENGINE_RT") is "1") RayTracing = true;
        if (float.TryParse(Environment.GetEnvironmentVariable("ENGINE_RT_SCALE"), out float rtScale)) RTScale = Math.Clamp(rtScale, 0.25f, 1f);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_AO_SCALE"), out int aoScale)) SsaoDownscale = Math.Clamp(aoScale, 1, 4);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_AO_SAMPLES"), out int aoSamples)) AOSamples = Math.Clamp(aoSamples, 4, 128);
        if (int.TryParse(Environment.GetEnvironmentVariable("ENGINE_SHADOW"), out int shadow)) ShadowResolution = Math.Clamp(shadow, 256, 8192);
    }

}
