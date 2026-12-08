using Silk.NET.OpenGL;

namespace Engine.Graphics;

/// <summary>
/// OpenGL implementation of <see cref="Gfx"/>: a straight pass-through to Silk.NET.OpenGL.
/// </summary>
public sealed class GfxGL : Gfx {
    private readonly GL gl;

    public GfxGL (Silk.NET.Windowing.IWindow window) {
        gl = window.CreateOpenGL();
    }

    public override bool IsVulkan => false;
    public override string BackendName => "OpenGL";

    /// <summary>The real GL entry points. Consumers that are GL-only (the ImGui editor UI)
    /// key off this being non-null to tell the backends apart — without it the editor treated
    /// every launch as Vulkan, skipped ImGui, and never opened a scene (so the renderer also
    /// found no camera).</summary>
    public override GL? RawGL => gl;

    public override GLEnum GetError () => gl.GetError();

    public override uint GenTexture () => gl.GenTexture();
    public override void DeleteTexture (uint texture) => gl.DeleteTexture(texture);
    public override void BindTexture (TextureTarget target, uint texture) => gl.BindTexture(target, texture);
    public override void ActiveTexture (TextureUnit texture) => gl.ActiveTexture(texture);
    public override unsafe void TexImage2D (TextureTarget target, int level, InternalFormat internalformat,
        uint width, uint height, int border, PixelFormat format, PixelType type, void* pixels)
        => gl.TexImage2D(target, level, internalformat, width, height, border, format, type, pixels);
    public override unsafe void TexImage3D (TextureTarget target, int level, InternalFormat internalformat,
        uint width, uint height, uint depth, int border, PixelFormat format, PixelType type, void* pixels)
        => gl.TexImage3D(target, level, internalformat, width, height, depth, border, format, type, pixels);
    public override unsafe void TexSubImage2D (TextureTarget target, int level, int xoffset, int yoffset,
        uint width, uint height, PixelFormat format, PixelType type, void* pixels)
        => gl.TexSubImage2D(target, level, xoffset, yoffset, width, height, format, type, pixels);
    public override unsafe void CopyTexSubImage2D (TextureTarget target, int level, int xoffset, int yoffset,
        int x, int y, uint width, uint height)
        => gl.CopyTexSubImage2D(target, level, xoffset, yoffset, x, y, width, height);
    public override void TexParameter (TextureTarget target, TextureParameterName pname, int param) => gl.TexParameter(target, pname, param);
    public override void TexParameter (TextureTarget target, TextureParameterName pname, float param) => gl.TexParameter(target, pname, param);
    public override void TexParameter (TextureTarget target, TextureParameterName pname, float[] param) => gl.TexParameter(target, pname, param);
    public override void GenerateMipmap (TextureTarget target) => gl.GenerateMipmap(target);
    public override void GetTexLevelParameter (TextureTarget target, int level, GetTextureParameter pname, out int param)
        => gl.GetTexLevelParameter(target, level, pname, out param);
    public override unsafe void GetTexImage (TextureTarget target, int level, PixelFormat format, PixelType type, void* pixels)
        => gl.GetTexImage(target, level, format, type, pixels);

    public override uint GenFramebuffer () => gl.GenFramebuffer();
    public override void DeleteFramebuffer (uint framebuffer) => gl.DeleteFramebuffer(framebuffer);
    public override void BindFramebuffer (FramebufferTarget target, uint framebuffer) => gl.BindFramebuffer(target, framebuffer);
    public override void FramebufferTexture2D (FramebufferTarget target, FramebufferAttachment attachment,
        TextureTarget textarget, uint texture, int level) => gl.FramebufferTexture2D(target, attachment, textarget, texture, level);
    public override void FramebufferTextureLayer (FramebufferTarget target, FramebufferAttachment attachment,
        uint texture, int level, int layer) => gl.FramebufferTextureLayer(target, attachment, texture, level, layer);
    public override GLEnum CheckFramebufferStatus (FramebufferTarget target) => gl.CheckFramebufferStatus(target);
    public override void DrawBuffer (GLEnum buf) => gl.DrawBuffer(buf);
    public override void DrawBuffer (DrawBufferMode buf) => gl.DrawBuffer(buf);
    public override void ReadBuffer (GLEnum src) => gl.ReadBuffer(src);
    public override void ReadBuffer (ReadBufferMode src) => gl.ReadBuffer(src);
    public override void DrawBuffers (GLEnum[] bufs) => gl.DrawBuffers(bufs);

    public override uint GenRenderbuffer () => gl.GenRenderbuffer();
    public override void DeleteRenderbuffer (uint renderbuffer) => gl.DeleteRenderbuffer(renderbuffer);
    public override void BindRenderbuffer (RenderbufferTarget target, uint renderbuffer) => gl.BindRenderbuffer(target, renderbuffer);
    public override void RenderbufferStorage (RenderbufferTarget target, InternalFormat internalformat, uint width, uint height)
        => gl.RenderbufferStorage(target, internalformat, width, height);
    public override void FramebufferRenderbuffer (FramebufferTarget target, FramebufferAttachment attachment,
        RenderbufferTarget renderbuffertarget, uint renderbuffer) => gl.FramebufferRenderbuffer(target, attachment, renderbuffertarget, renderbuffer);

    public override void Clear (ClearBufferMask mask) => gl.Clear(mask);
    public override void ClearColor (float red, float green, float blue, float alpha) => gl.ClearColor(red, green, blue, alpha);
    public override void ClearBuffer (GLEnum buffer, int drawbuffer, float[] value) => gl.ClearBuffer(buffer, drawbuffer, value);

    public override void Enable (EnableCap cap) => gl.Enable(cap);
    public override void Disable (EnableCap cap) => gl.Disable(cap);
    public override bool IsEnabled (EnableCap cap) => gl.IsEnabled(cap);
    public override void BlendFunc (BlendingFactor sfactor, BlendingFactor dfactor) => gl.BlendFunc(sfactor, dfactor);
    public override void CullFace (TriangleFace mode) => gl.CullFace(mode);
    public override void FrontFace (FrontFaceDirection mode) => gl.FrontFace(mode);
    public override void DepthFunc (DepthFunction func) => gl.DepthFunc(func);
    public override void DepthMask (bool flag) => gl.DepthMask(flag);
    public override void ColorMask (bool red, bool green, bool blue, bool alpha) => gl.ColorMask(red, green, blue, alpha);
    public override void DepthRange (double near, double far) => gl.DepthRange(near, far);
    public override void Viewport (int x, int y, uint width, uint height) => gl.Viewport(x, y, width, height);
    public override void Scissor (int x, int y, uint width, uint height) => gl.Scissor(x, y, width, height);
    public override void PolygonMode (TriangleFace face, GLEnum mode) => gl.PolygonMode(face, mode);
    public override void PolygonOffset (float factor, float units) => gl.PolygonOffset(factor, units);

    public override uint GenBuffer () => gl.GenBuffer();
    public override void DeleteBuffer (uint buffer) => gl.DeleteBuffer(buffer);
    public override void BindBuffer (GLEnum target, uint buffer) => gl.BindBuffer(target, buffer);
    public override void BindBuffer (BufferTargetARB target, uint buffer) => gl.BindBuffer(target, buffer);
    public override unsafe void BufferData (GLEnum target, nuint size, void* data, GLEnum usage)
        => gl.BufferData(target, size, data, usage);
    public override unsafe void BufferData (BufferTargetARB target, nuint size, void* data, BufferUsageARB usage)
        => gl.BufferData(target, size, data, usage);
    public override unsafe void BufferSubData (GLEnum target, nint offset, nuint size, void* data)
        => gl.BufferSubData(target, offset, size, data);
    public override unsafe void BufferSubData (BufferTargetARB target, nint offset, nuint size, void* data)
        => gl.BufferSubData(target, offset, size, data);

    public override uint GenVertexArray () => gl.GenVertexArray();
    public override void DeleteVertexArray (uint array) => gl.DeleteVertexArray(array);
    public override void BindVertexArray (uint array) => gl.BindVertexArray(array);
    public override void EnableVertexAttribArray (uint index) => gl.EnableVertexAttribArray(index);
    public override unsafe void VertexAttribPointer (uint index, int size, VertexAttribPointerType type,
        bool normalized, uint stride, void* pointer) => gl.VertexAttribPointer(index, size, type, normalized, stride, pointer);
    public override void VertexAttribDivisor (uint index, uint divisor) => gl.VertexAttribDivisor(index, divisor);

    public override void DrawArrays (PrimitiveType mode, int first, uint count) => gl.DrawArrays(mode, first, count);
    public override unsafe void DrawElements (PrimitiveType mode, uint count, DrawElementsType type, void* indices)
        => gl.DrawElements(mode, count, type, indices);
    public override unsafe void DrawElementsInstanced (PrimitiveType mode, uint count, DrawElementsType type,
        void* indices, uint instancecount) => gl.DrawElementsInstanced(mode, count, type, indices, instancecount);

    public override uint CreateShader (ShaderType type) => gl.CreateShader(type);
    public override void ShaderSource (uint shader, string source) => gl.ShaderSource(shader, source);
    public override void CompileShader (uint shader) => gl.CompileShader(shader);
    public override void GetShader (uint shader, ShaderParameterName pname, out int param) => gl.GetShader(shader, pname, out param);
    public override string GetShaderInfoLog (uint shader) => gl.GetShaderInfoLog(shader);
    public override void DeleteShader (uint shader) => gl.DeleteShader(shader);

    public override uint CreateProgram () => gl.CreateProgram();
    public override void AttachShader (uint program, uint shader) => gl.AttachShader(program, shader);
    public override void DetachShader (uint program, uint shader) => gl.DetachShader(program, shader);
    public override void LinkProgram (uint program) => gl.LinkProgram(program);
    public override void GetProgram (uint program, ProgramPropertyARB pname, out int param) => gl.GetProgram(program, pname, out param);
    public override void GetProgram (uint program, GLEnum pname, out int param) => gl.GetProgram(program, pname, out param);
    public override string GetProgramInfoLog (uint program) => gl.GetProgramInfoLog(program);
    public override void DeleteProgram (uint program) => gl.DeleteProgram(program);
    public override void UseProgram (uint program) => gl.UseProgram(program);

    public override string GetActiveUniform (uint program, uint index, out int size, out UniformType type)
        => gl.GetActiveUniform(program, index, out size, out type);
    public override unsafe void GetActiveUniforms (uint program, uint uniformCount, uint* uniformIndices,
        GLEnum pname, int* parameters) => gl.GetActiveUniforms(program, uniformCount, uniformIndices, pname, parameters);
    public override int GetUniformLocation (uint program, string name) => gl.GetUniformLocation(program, name);

    public override void Uniform1 (int location, int v0) => gl.Uniform1(location, v0);
    public override void Uniform1 (int location, float v0) => gl.Uniform1(location, v0);
    public override unsafe void Uniform1 (int location, uint count, float[] value) => gl.Uniform1(location, count, value);
    public override unsafe void Uniform1 (int location, uint count, int[] value) => gl.Uniform1(location, count, value);
    public override void Uniform2 (int location, float v0, float v1) => gl.Uniform2(location, v0, v1);
    public override void Uniform3 (int location, float v0, float v1, float v2) => gl.Uniform3(location, v0, v1, v2);
    public override unsafe void Uniform3 (int location, uint count, ref float value) => gl.Uniform3(location, count, ref value);
    public override void Uniform4 (int location, float v0, float v1, float v2, float v3) => gl.Uniform4(location, v0, v1, v2, v3);
    public override unsafe void UniformMatrix4 (int location, uint count, bool transpose, float* value)
        => gl.UniformMatrix4(location, count, transpose, value);

    public override uint GenQuery () => gl.GenQuery();
    public override void DeleteQuery (uint id) => gl.DeleteQuery(id);
    public override void BeginQuery (QueryTarget target, uint id) => gl.BeginQuery(target, id);
    public override void EndQuery (QueryTarget target) => gl.EndQuery(target);
    public override void GetQueryObject (uint id, QueryObjectParameterName pname, out int param) => gl.GetQueryObject(id, pname, out param);
    public override void GetQueryObject (uint id, QueryObjectParameterName pname, out long param) => gl.GetQueryObject(id, pname, out param);

    public override unsafe void ReadPixels (int x, int y, uint width, uint height, PixelFormat format, PixelType type, void* pixels)
        => gl.ReadPixels(x, y, width, height, format, type, pixels);
    public override void BlitFramebuffer (int srcX0, int srcY0, int srcX1, int srcY1,
        int dstX0, int dstY0, int dstX1, int dstY1, ClearBufferMask mask, BlitFramebufferFilter filter)
        => gl.BlitFramebuffer(srcX0, srcY0, srcX1, srcY1, dstX0, dstY0, dstX1, dstY1, mask, filter);

    public override void Dispose () {
        gl.Dispose();
    }
}
