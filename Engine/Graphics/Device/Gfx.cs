using Silk.NET.OpenGL;

namespace Engine.Graphics;

/// <summary>
/// The graphics device the renderer talks to. It mirrors the OpenGL subset the engine uses,
/// keeping every call site untouched: the OpenGL backend (<see cref="GfxGL"/>) forwards to
/// Silk.NET.OpenGL, and the Vulkan backend (<see cref="GfxVulkan"/>) translates the same
/// calls into Vulkan commands.
///
/// Handles (textures, framebuffers, buffers, VAOs, shaders, programs, queries) are opaque
/// uint ids owned by the device. Under Vulkan they index device-side tables instead of being
/// driver-generated object names.
/// </summary>
public abstract class Gfx : IDisposable {

    /// <summary>Backend currently in use. Set before the renderer is constructed.</summary>
    public static Gfx Current = null!;

    public abstract bool IsVulkan { get; }
    public abstract string BackendName { get; }

    /// <summary>Native GL entry points, or null on backends without one (Vulkan). Used by
    /// consumers that are GL-only, such as the ImGui editor UI.</summary>
    public virtual Silk.NET.OpenGL.GL? RawGL => null;

    /// <summary>Swapchain acquire / begin of the recorded frame. No-op for OpenGL.</summary>
    public virtual void BeginFrame () { }
    /// <summary>Present / end of the recorded frame. No-op for OpenGL.</summary>
    public virtual void EndFrame () { }
    public virtual void Flush () { }

    public virtual void Dispose () { }

    /// Frame-counter guard: the Vulkan backend resets its per-frame uniform ring here.
    public virtual int FrameIndex => 0;

    public abstract GLEnum GetError ();

    // ---------------------------------------------------------------- textures

    public abstract uint GenTexture ();
    public abstract void DeleteTexture (uint texture);
    public abstract void BindTexture (TextureTarget target, uint texture);
    public abstract void ActiveTexture (TextureUnit texture);

    public abstract unsafe void TexImage2D (TextureTarget target, int level, InternalFormat internalformat,
        uint width, uint height, int border, PixelFormat format, PixelType type, void* pixels);
    public abstract unsafe void TexImage3D (TextureTarget target, int level, InternalFormat internalformat,
        uint width, uint height, uint depth, int border, PixelFormat format, PixelType type, void* pixels);
    public abstract unsafe void TexSubImage2D (TextureTarget target, int level, int xoffset, int yoffset,
        uint width, uint height, PixelFormat format, PixelType type, void* pixels);
    public abstract unsafe void CopyTexSubImage2D (TextureTarget target, int level, int xoffset, int yoffset,
        int x, int y, uint width, uint height);

    public abstract void TexParameter (TextureTarget target, TextureParameterName pname, int param);
    public abstract void TexParameter (TextureTarget target, TextureParameterName pname, float param);
    public abstract void TexParameter (TextureTarget target, TextureParameterName pname, float[] param);

    public abstract void GenerateMipmap (TextureTarget target);
    public abstract void GetTexLevelParameter (TextureTarget target, int level, GetTextureParameter pname, out int param);
    public abstract unsafe void GetTexImage (TextureTarget target, int level, PixelFormat format, PixelType type, void* pixels);

    // ----------------------------------------------------------- framebuffers

    public abstract uint GenFramebuffer ();
    public abstract void DeleteFramebuffer (uint framebuffer);
    public abstract void BindFramebuffer (FramebufferTarget target, uint framebuffer);
    public abstract void FramebufferTexture2D (FramebufferTarget target, FramebufferAttachment attachment,
        TextureTarget textarget, uint texture, int level);
    public abstract void FramebufferTextureLayer (FramebufferTarget target, FramebufferAttachment attachment,
        uint texture, int level, int layer);
    public abstract GLEnum CheckFramebufferStatus (FramebufferTarget target);
    public abstract void DrawBuffer (GLEnum buf);
    public abstract void DrawBuffer (DrawBufferMode buf);
    public abstract void ReadBuffer (GLEnum src);
    public abstract void ReadBuffer (ReadBufferMode src);
    public abstract void DrawBuffers (GLEnum[] bufs);

    public abstract uint GenRenderbuffer ();
    public abstract void DeleteRenderbuffer (uint renderbuffer);
    public abstract void BindRenderbuffer (RenderbufferTarget target, uint renderbuffer);
    public abstract void RenderbufferStorage (RenderbufferTarget target, InternalFormat internalformat, uint width, uint height);
    public abstract void FramebufferRenderbuffer (FramebufferTarget target, FramebufferAttachment attachment,
        RenderbufferTarget renderbuffertarget, uint renderbuffer);

    // ---------------------------------------------------------------- clears

    public abstract void Clear (Silk.NET.OpenGL.ClearBufferMask mask);
    public abstract void ClearColor (float red, float green, float blue, float alpha);
    public abstract void ClearBuffer (GLEnum buffer, int drawbuffer, float[] value);

    // ---------------------------------------------------------------- state

    public abstract void Enable (EnableCap cap);
    public abstract void Disable (EnableCap cap);
    public abstract bool IsEnabled (EnableCap cap);
    public abstract void BlendFunc (BlendingFactor sfactor, BlendingFactor dfactor);
    public abstract void CullFace (TriangleFace mode);
    public abstract void FrontFace (FrontFaceDirection mode);
    public abstract void DepthFunc (DepthFunction func);
    public abstract void DepthMask (bool flag);
    public abstract void ColorMask (bool red, bool green, bool blue, bool alpha);
    public abstract void DepthRange (double near, double far);
    public abstract void Viewport (int x, int y, uint width, uint height);
    public virtual void Viewport (Silk.NET.Maths.Vector2D<int> size) => Viewport(0, 0, (uint)size.X, (uint)size.Y);
    public abstract void Scissor (int x, int y, uint width, uint height);
    public abstract void PolygonMode (TriangleFace face, GLEnum mode);
    public abstract void PolygonOffset (float factor, float units);

    // --------------------------------------------------------------- buffers

    public abstract uint GenBuffer ();
    public abstract void DeleteBuffer (uint buffer);
    public abstract void BindBuffer (GLEnum target, uint buffer);
    public abstract void BindBuffer (BufferTargetARB target, uint buffer);
    public abstract unsafe void BufferData (GLEnum target, nuint size, void* data, GLEnum usage);
    public abstract unsafe void BufferData (BufferTargetARB target, nuint size, void* data, BufferUsageARB usage);
    public abstract unsafe void BufferSubData (GLEnum target, nint offset, nuint size, void* data);
    public abstract unsafe void BufferSubData (BufferTargetARB target, nint offset, nuint size, void* data);

    // ------------------------------------------------------------------ VAO

    public abstract uint GenVertexArray ();
    public abstract void DeleteVertexArray (uint array);
    public abstract void BindVertexArray (uint array);
    public abstract void EnableVertexAttribArray (uint index);
    public abstract unsafe void VertexAttribPointer (uint index, int size, VertexAttribPointerType type,
        bool normalized, uint stride, void* pointer);
    public abstract void VertexAttribDivisor (uint index, uint divisor);

    // ---------------------------------------------------------------- draws

    public abstract void DrawArrays (PrimitiveType mode, int first, uint count);
    public abstract unsafe void DrawElements (PrimitiveType mode, uint count, DrawElementsType type, void* indices);
    public abstract unsafe void DrawElementsInstanced (PrimitiveType mode, uint count, DrawElementsType type,
        void* indices, uint instancecount);

    // --------------------------------------------------------------- shaders

    public abstract uint CreateShader (ShaderType type);
    public abstract void ShaderSource (uint shader, string source);
    public abstract void CompileShader (uint shader);
    public abstract void GetShader (uint shader, ShaderParameterName pname, out int param);
    public abstract string GetShaderInfoLog (uint shader);
    public abstract void DeleteShader (uint shader);

    public abstract uint CreateProgram ();
    public abstract void AttachShader (uint program, uint shader);
    public abstract void DetachShader (uint program, uint shader);
    public abstract void LinkProgram (uint program);
    public abstract void GetProgram (uint program, ProgramPropertyARB pname, out int param);
    public abstract void GetProgram (uint program, GLEnum pname, out int param);
    public abstract string GetProgramInfoLog (uint program);
    public abstract void DeleteProgram (uint program);
    public abstract void UseProgram (uint program);

    public abstract string GetActiveUniform (uint program, uint index, out int size, out UniformType type);
    public abstract unsafe void GetActiveUniforms (uint program, uint uniformCount, uint* uniformIndices,
        GLEnum pname, int* parameters);
    public abstract int GetUniformLocation (uint program, string name);

    public abstract void Uniform1 (int location, int v0);
    public abstract void Uniform1 (int location, float v0);
    public abstract unsafe void Uniform1 (int location, uint count, float[] value);
    public abstract unsafe void Uniform1 (int location, uint count, int[] value);
    public abstract void Uniform2 (int location, float v0, float v1);
    public abstract void Uniform3 (int location, float v0, float v1, float v2);
    public abstract unsafe void Uniform3 (int location, uint count, ref float value);
    public abstract void Uniform4 (int location, float v0, float v1, float v2, float v3);
    public abstract unsafe void UniformMatrix4 (int location, uint count, bool transpose, float* value);

    // --------------------------------------------------------------- queries

    public abstract uint GenQuery ();
    public abstract void DeleteQuery (uint id);
    public abstract void BeginQuery (QueryTarget target, uint id);
    public abstract void EndQuery (QueryTarget target);
    public abstract void GetQueryObject (uint id, QueryObjectParameterName pname, out int param);
    public abstract void GetQueryObject (uint id, QueryObjectParameterName pname, out long param);

    // ------------------------------------------------------------------ misc

    public abstract unsafe void ReadPixels (int x, int y, uint width, uint height, PixelFormat format, PixelType type, void* pixels);
    public abstract void BlitFramebuffer (int srcX0, int srcY0, int srcX1, int srcY1,
        int dstX0, int dstY0, int dstX1, int dstY1, Silk.NET.OpenGL.ClearBufferMask mask, BlitFramebufferFilter filter);
}
