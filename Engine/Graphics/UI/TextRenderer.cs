using Silk.NET.OpenGL;

namespace Engine.Graphics.UI;


public partial class TextRenderer : IDisposable {
    public unsafe TextRenderer () {
        GL = Renderer.GL;
        _atlas = Assets.LoadFont(Assets.DefaultFontPath, 24);
        _graphAtlas = Assets.LoadFont(Assets.DefaultFontPath, 20);
        _material = AssetsEngine._mat_Text;
        
        _vao = GL.GenVertexArray();
        _vbo = GL.GenBuffer();
        _solidTexture = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _solidTexture);
        byte[] whitePixel = { 255, 255, 255, 255 };
        fixed (byte* pixel = whitePixel) GL.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, 1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, pixel);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);

        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);

        uint stride = (uint)(4*sizeof(float));
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, stride, (void*)0);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, (void*)(2*sizeof(float)));

        Engine.Instance.de_StateReset += Reset;
    }

    struct Vertex {
        public Vector2 Pos;
        public Vector2 UV;
    }

    Gfx GL;
    FontAtlas _atlas;
    FontAtlas _graphAtlas;
    uint _vao, _vbo;
    Material _material;

    List<Vertex> _vertices = new List<Vertex>();
    
    private readonly static List<TextRenderInfo> Texts = new List<TextRenderInfo>();
    public static void AddText (string _text) {
        Texts.Add(new (_text));
    }
    public static void AddText (object obj) {
        Texts.Add(new TextRenderInfo(obj?.ToString()));
    }

    private uint _solidTexture;

    public void Reset () {
        Texts.Clear();
    }

    public unsafe void DrawText (string text, float x, float y, int targetWidth, int targetHeight,
        bool graphFont = false, Vector3? textColor = null, bool compositeWithBackground = false) {
        FontAtlas atlas = graphFont ? _graphAtlas : _atlas;
        _vertices.Clear();
        float cursorX = x;
        float screenWidth = Windows.Window.Size.X;
        float screenHeight = Windows.Window.Size.Y;

        foreach (char c in text) {
            if (!atlas.Chars.TryGetValue(c, out FontAtlas.CharInfo ci)) continue;

            float x0 = cursorX + ci.XOffset;
            float y0 = y + ci.YOffset;
            float x1 = x0 + ci.Width;
            float y1 = y0 + ci.Height;

            /// two triangles per glyph
            _vertices.Add(new Vertex { Pos = new Vector2(x0, y0), UV = new Vector2(ci.U0, ci.V0) });
            _vertices.Add(new Vertex { Pos = new Vector2(x1, y0), UV = new Vector2(ci.U1, ci.V0) });
            _vertices.Add(new Vertex { Pos = new Vector2(x1, y1), UV = new Vector2(ci.U1, ci.V1) });

            _vertices.Add(new Vertex { Pos = new Vector2(x0, y0), UV = new Vector2(ci.U0, ci.V0) });
            _vertices.Add(new Vertex { Pos = new Vector2(x1, y1), UV = new Vector2(ci.U1, ci.V1) });
            _vertices.Add(new Vertex { Pos = new Vector2(x0, y1), UV = new Vector2(ci.U0, ci.V1) });

            cursorX += ci.XAdvance;
        }

        Matrix4x4 ortho = Matrix4x4.CreateOrthographicOffCenter(0, targetWidth, targetHeight, 0, -1f, 1f);

        bool depthWasEnabled = GL.IsEnabled(EnableCap.DepthTest);
        bool blendWasEnabled = GL.IsEnabled(EnableCap.Blend);
        GL.Disable(EnableCap.DepthTest);
        if (compositeWithBackground) GL.Disable(EnableCap.Blend);
        else {
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        }

        _material.shader.Use();
        _material.shader.SetMatrix4x4(Shader.uProjection, ortho);
        _material.Apply();
        _material.shader.SetVector3(Shader.uColor, textColor ?? Vector3.One);
        _material.shader.SetFloat("uAlpha", 1f);
        _material.shader.SetFloat("uAlphaCutoff", 0f);
        _material.shader.SetInt("uCompositeWithBackground", compositeWithBackground ? 1 : 0);
        _material.shader.SetVector2("uViewportSize", new Vector2(targetWidth, targetHeight));
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, atlas.TextureId);
        if (compositeWithBackground) {
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, _textBackgroundTexture);
            _material.shader.SetInt("uBackgroundTexture", 1);
        }

        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);

        Vertex[] arr = _vertices.ToArray();
        fixed (Vertex* ptr = arr) {
            GL.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(arr.Length*sizeof(Vertex)), ptr, BufferUsageARB.StreamDraw);
        }

        GL.DrawArrays(PrimitiveType.Triangles, 0, (uint)arr.Length);
        Renderer.Instance.Stats.DrawCallsUI++;

        if (depthWasEnabled) GL.Enable(EnableCap.DepthTest);
        else GL.Disable(EnableCap.DepthTest);
        if (blendWasEnabled) GL.Enable(EnableCap.Blend);
        else GL.Disable(EnableCap.Blend);
        GL.ActiveTexture(TextureUnit.Texture0);
    }


    public void Dispose () {
        GL.DeleteVertexArray(_vao);
        GL.DeleteBuffer(_vbo);
        GL.DeleteTexture(_solidTexture);
        DisposeF3();
        //_material.Dispose();
        _atlas.Dispose();
        _graphAtlas.Dispose();
    }

}
