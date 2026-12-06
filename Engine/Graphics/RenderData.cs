namespace Engine.Graphics;


/// <summary>How a mesh's surface normals are interpolated.</summary>
public enum ShadingMode {
    /// <summary>Interpolate the mesh's (possibly baked-smoothed) vertex normals.</summary>
    Smooth,
    /// <summary>Per-face geometric normals — every triangle reads as a flat plane.</summary>
    Flat,
    /// <summary>Smooth within <see cref="MeshComponent.SmoothAngle"/> degrees, flat across sharper creases.</summary>
    Auto,
}


public struct RenderData () {

    public Matrix4x4 model;

    /// <summary>Normal shading, as <see cref="ShadingMode"/>. Kept on the draw (not the shared material) so one mesh instance can be flat while the others stay smooth.</summary>
    public byte shading;
    /// <summary>Auto-smooth crease threshold in degrees; ignored by the other modes.</summary>
    public float shadingAngle = 60f;

    public Mesh mesh = null!;
    public Material material = null!;
    public Silk.NET.OpenGL.PrimitiveType primitiveType = Silk.NET.OpenGL.PrimitiveType.Triangles;
    
    /// Which slice of the mesh's index buffer to draw. indexCount == 0 means "whole mesh" —
    /// DrawRenderInfo/DrawInstancedRun fall back to mesh._indexCount in that case.
    public uint indexOffset = 0;
    public uint indexCount = 0;

}
