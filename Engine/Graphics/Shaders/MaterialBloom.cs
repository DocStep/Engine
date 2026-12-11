using Silk.NET.OpenGL;

namespace Engine.Graphics;

/// <summary>
/// Threshold + downsample pass for bloom. Texel size follows the view being rendered, so
/// secondary stacks (editor game view, prefab preview) blur by their own resolution.
/// </summary>
public class MaterialBloomPrefilter : Material {
    public MaterialBloomPrefilter (Shader shader) : base(shader) { }

    public const string uThreshold = "uThreshold";
    public const string uKnee = "uKnee";

    public override void ApplyCustom () {
        Vector2 viewSize = Renderer.Instance.ActiveViewSize;
        shader.SetVector2(Shader.uTexelSize, new Vector2(1f/viewSize.X, 1f/viewSize.Y));
        RenderSettings settings = Renderer.Instance.Settings;
        shader.SetFloat(uThreshold, settings.BloomThreshold);
        shader.SetFloat(uKnee, settings.BloomKnee);
    }
}

/// <summary>
/// One direction of the separable bloom blur. Direction is per material, so the horizontal
/// and vertical passes can share the shader without re-uploading uniforms mid-pass.
/// </summary>
public class MaterialBloomBlur : Material {
    public MaterialBloomBlur (Shader shader) : base(shader) { }

    [Hide] public Vector2 direction = new(1f, 0f);
    public float radius = 2f;

    public const string uDirection = "uDirection";
    public const string uRadius = "uRadius";
    /// Taps per side (1..8), from RenderSettings.BloomSamples.
    public const string uTaps = "uTaps";

    public override void ApplyCustom () {
        Vector2 bloomSize = Renderer.Instance.ActiveViewStack?.BloomSize ?? Vector2.One;
        shader.SetVector2(Shader.uTexelSize,
            new Vector2(1f/Math.Max(1f, bloomSize.X), 1f/Math.Max(1f, bloomSize.Y)));
        shader.SetVector2(uDirection, direction);
        /// Radius is the user-facing "halo spread"; the per-material default is the fallback
        /// for previews, which have no render settings of their own.
        shader.SetFloat(uRadius, Math.Max(0.5f, Renderer.Instance.Settings.BloomRadius));
        shader.SetInt(uTaps, Math.Clamp(Renderer.Instance.Settings.BloomSamples, 1, 8));
    }
}
