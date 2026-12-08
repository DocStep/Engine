namespace Engine.Graphics;


/// <summary>How a mesh's surface normals are interpolated.</summary>
public enum ShadingMode {
    /// <summary>
    /// Render the normals authored in the model file. Blender exports keep their per-face
    /// split normals, so sharp edges stay sharp and smooth regions stay smooth — exactly the
    /// result the artist saw when shading the model. This is the default.
    /// </summary>
    Model = 0,
    /// <summary>
    /// Ignore the authored splits and average every face sharing a position, giving a fully
    /// smooth surface (the "Shade Smooth" look without sharp edges).
    /// </summary>
    Smooth = 1,
    /// <summary>Per-face geometric normals — every triangle reads as a flat plane.</summary>
    Flat = 2,
}


public struct RenderData () {

    public Matrix4x4 model;

    /// <summary>Normal shading, as <see cref="ShadingMode"/>. Kept on the draw (not the shared material) so one mesh instance can be flat while the others stay smooth.</summary>
    public byte shading;

    public Mesh mesh = null!;
    public Material material = null!;
    public Silk.NET.OpenGL.PrimitiveType primitiveType = Silk.NET.OpenGL.PrimitiveType.Triangles;
    
    /// Which slice of the mesh's index buffer to draw. indexCount == 0 means "whole mesh" —
    /// DrawRenderInfo/DrawInstancedRun fall back to mesh._indexCount in that case.
    public uint indexOffset = 0;
    public uint indexCount = 0;

}
