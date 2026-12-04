using Silk.NET.OpenGL;

namespace Engine.Graphics;


public class MaterialSSAO : Material {
    public MaterialSSAO (Shader shader) : base(shader) { }

    [Hide] public Matrix4x4 invProjection;
    public float radius = 0.5f;
    public float bias = 0.05f;
    public float strength = 1f;
    //public float power = 1.5f;
    public float sampleCount = 32f;


    public override void ApplyCustom () {
        if (Renderer.Instance.Camera is null) return;

        Matrix4x4.Invert(Renderer.Instance.m4x4_Projection, out invProjection);

        shader.SetMatrix4x4(Shader.uProjection, Renderer.Instance.m4x4_Projection);
        shader.SetMatrix4x4(Shader.uInvProjection, invProjection);
        /// AO can run below scene resolution; texel size must match the AO target, not the view
        Vector2 viewSize = Renderer.Instance.ActiveViewStack?.PassSize ?? Renderer.Instance.ActiveViewSize;
        shader.SetVector2(Shader.uTexelSize, new Vector2(1f/viewSize.X, 1f/viewSize.Y));
        shader.SetFloat(Shader.uRadius, radius);
        shader.SetFloat(Shader.uBias, bias);
        shader.SetFloat(Shader.uStrength, strength);
        shader.SetFloat(Shader.uNear, Renderer.Instance.Camera.Near);
        shader.SetFloat(Shader.uFar, Renderer.Instance.Camera.Far);
        shader.SetFloat(Shader.uSampleCount, sampleCount);
        shader.SetInt(Shader.uNormal, 2);
    }

}
