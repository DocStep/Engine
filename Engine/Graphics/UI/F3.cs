using Silk.NET.OpenGL;

namespace Engine.Graphics.UI;

/// F3 performance overlay. Kept separate from the regular text renderer while
/// sharing its GL resources and the common performance graph series.
public partial class TextRenderer {
    private bool _renderF3;
    public PerformanceGraphSeries FpsGraph { get; } = new(1000);
    public PerformanceGraphSeries GcGraph { get; } = new(1000);
    private long _lastAllocatedBytes;
    private uint _textBackgroundTexture;
    private int _textBackgroundWidth;
    private int _textBackgroundHeight;

    public bool renderF3 {
        get => _renderF3;
        set => _renderF3 = value;
    }

    internal void Draw () {
        float frameMs = (float)(Time.unscaledDeltaTime * 1000d);
        if (float.IsNaN(frameMs) || float.IsInfinity(frameMs)) frameMs = 0;
        FpsGraph.Add(frameMs);

        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread();
        float gcMb = _lastAllocatedBytes == 0 || allocatedBytes < _lastAllocatedBytes
            ? 0 : (allocatedBytes - _lastAllocatedBytes) / (1024f * 1024f);
        _lastAllocatedBytes = allocatedBytes;
        GcGraph.Add(gcMb);

        if (Input.Inputs.Actions[Input.Inputs.F3].pressedDown) _renderF3 = !_renderF3;
        if (!_renderF3) return;

        int targetWidth = Renderer.Instance.Width;
        int targetHeight = Renderer.Instance.Height;
        GL.Viewport(0, 0, (uint)targetWidth, (uint)targetHeight);
        GL.Disable(EnableCap.CullFace);

        float panelWidth = Math.Min(400f, targetWidth - 12f);
        float panelX = targetWidth - panelWidth - 6f;
        DrawPanelRect(panelX, 6f, panelWidth, PerformanceGraphStyle.PanelHeight, PerformanceGraphStyle.OverlayBackground);
        float totalThreadMb = allocatedBytes / (1024f * 1024f);
        DrawGraph(FpsGraph, 33.3f, targetWidth, panelX + PerformanceGraphStyle.GraphPadding, 6, PerformanceGraphStyle.Fps);
        DrawGraph(GcGraph, 0.5f, targetWidth, panelX + PerformanceGraphStyle.GraphPadding,
            6f + PerformanceGraphStyle.SecondGraphOffset, PerformanceGraphStyle.Gc);

        /// Copy from the post-process output (RGBA8), never from whatever FBO happened to be bound.
        Renderer.Instance.PostProcess.BindOutputForOverlay();
        CaptureTextBackground(targetWidth, targetHeight);
        DrawGraphLabels(FpsGraph, 33.3f, targetWidth, panelX + PerformanceGraphStyle.GraphPadding, 6, PerformanceGraphStyle.Fps,
            $"{Time.FPS:0} FPS", $"{frameMs:0.0} ms", null);
        DrawGraphLabels(GcGraph, 0.5f, targetWidth, panelX + PerformanceGraphStyle.GraphPadding,
            6f + PerformanceGraphStyle.SecondGraphOffset, PerformanceGraphStyle.Gc,
            "GC", $"{gcMb:0.00} MB", $"Total: {totalThreadMb:0.0} MB");

        /// The composite background replacement erases any glyph pixels a later line covers,
        /// so the line pitch has to clear the 24 px atlas glyph boxes (with their offsets).
        float linePitch = _atlas.FontSize + 8f;
        int count = Texts.Count;
        for (int i = 0; i < count; i++)
            DrawText(Texts[i].text, Constants.textRendererMarginLeft, (i + 1) * linePitch, targetWidth, targetHeight,
                false, Vector3.One, compositeWithBackground: true);
    }

    private void DrawGraphLabels (PerformanceGraphSeries graph, float baseline, int width, float x, float top, Vector4 color,
        string primaryText, string detailText, string? secondaryText) {
        float graphWidth = Math.Min(456f, width - x - 12f);
        float max = graph.Max(baseline);
        max = graph == FpsGraph ? MathF.Ceiling(max / 10f) * 10f : MathF.Ceiling(max * 10f) / 10f;
        DrawColoredText(primaryText, x, top + 24f, width, Renderer.Instance.Height, color);
        DrawColoredText(detailText, x + (graph == FpsGraph ? 75f : 85f), top + 24f, width, Renderer.Instance.Height, PerformanceGraphStyle.Dim);
        if (PerformanceGraphStyle.ShowTotal && secondaryText is not null)
            DrawColoredText(secondaryText, x + 200f, top + 24f, width, Renderer.Instance.Height, PerformanceGraphStyle.Dim);
        DrawColoredText(graph == FpsGraph ? $"{max:0} ms" : $"{max:0.00} MB",
            x + graphWidth - (graph == FpsGraph ? 54f : 64f), top + 24f, width, Renderer.Instance.Height, PerformanceGraphStyle.Dim);
    }

    private unsafe void CaptureTextBackground (int width, int height) {
        if (_textBackgroundTexture == 0) _textBackgroundTexture = GL.GenTexture();
        GL.ActiveTexture(TextureUnit.Texture1);
        GL.BindTexture(TextureTarget.Texture2D, _textBackgroundTexture);
        if (_textBackgroundWidth != width || _textBackgroundHeight != height) {
            GL.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)width, (uint)height, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, null);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            _textBackgroundWidth = width;
            _textBackgroundHeight = height;
        }
        GL.CopyTexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, 0, 0, (uint)width, (uint)height);
        GL.ActiveTexture(TextureUnit.Texture0);
    }

    private void DisposeF3 () {
        if (_textBackgroundTexture != 0) GL.DeleteTexture(_textBackgroundTexture);
        _textBackgroundTexture = 0;
    }

    private unsafe void DrawGraph (PerformanceGraphSeries graph, float baseline, int width, float x, float top, Vector4 color) {
        float graphWidth = Math.Min(456f, width - x - 12f);
        const float graphHeight = 57f;
        int count = graph.Count;
        float max = graph.Max(baseline);
        max = graph == FpsGraph ? MathF.Ceiling(max / 10f) * 10f : MathF.Ceiling(max * 10f) / 10f;
        Vector2[] points = new Vector2[count];
        for (int i = 0; i < count; i++)
            points[i] = new Vector2(x + graphWidth * i / Math.Max(1, count - 1), top + 95f - graphHeight * Math.Clamp(graph.Get(i) / max, 0f, 1f));

        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _material.shader.Use();
        _material.shader.SetMatrix4x4(Shader.uProjection, Matrix4x4.CreateOrthographicOffCenter(0, width, Renderer.Instance.Height, 0, -1f, 1f));
        _material.Apply();
        _material.shader.SetInt("uCompositeWithBackground", 0);
        _material.shader.SetVector3(Shader.uColor, new Vector3(color.X, color.Y, color.Z));
        _material.shader.SetFloat("uAlpha", 1f);
        _material.shader.SetFloat("uAlphaCutoff", 0f);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _solidTexture);
        byte[] pixel = { 255, 255, 255, (byte)(color.W * 255f) };
        unsafe { fixed (byte* p = pixel) GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, 1, 1, PixelFormat.Rgba, PixelType.UnsignedByte, p); }
        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        _vertices.Clear();
        for (int gridIndex = 0; gridIndex <= 3; gridIndex++) {
            float gy = top + 38f + graphHeight * gridIndex / 3f;
            Vector2 a = new(x, gy), b = new(x + graphWidth, gy + 1f), uv = new(0.5f);
            _vertices.Add(new Vertex { Pos = a, UV = uv }); _vertices.Add(new Vertex { Pos = new Vector2(b.X, a.Y), UV = uv }); _vertices.Add(new Vertex { Pos = b, UV = uv });
            _vertices.Add(new Vertex { Pos = a, UV = uv }); _vertices.Add(new Vertex { Pos = b, UV = uv }); _vertices.Add(new Vertex { Pos = new Vector2(a.X, b.Y), UV = uv });
        }
        _material.shader.SetVector3(Shader.uColor, new Vector3(PerformanceGraphStyle.Grid.X, PerformanceGraphStyle.Grid.Y, PerformanceGraphStyle.Grid.Z));
        _material.shader.SetFloat("uAlpha", PerformanceGraphStyle.Grid.W);
        UploadAndDraw();

        _vertices.Clear();
        _material.shader.SetVector3(Shader.uColor, new Vector3(color.X, color.Y, color.Z));
        _material.shader.SetFloat("uAlpha", color.W);
        for (int i = 1; i < count; i++) {
            Vector2 a = points[i - 1], b = points[i];
            Vector2 delta = b - a;
            float length = delta.Length();
            if (length <= 0.001f) continue;
            Vector2 normal = new Vector2(-delta.Y, delta.X) / length * 0.5f;
            Vector2 a0 = a + normal, a1 = a - normal, b0 = b + normal, b1 = b - normal;
            _vertices.Add(new Vertex { Pos = a0, UV = new Vector2(0.5f) }); _vertices.Add(new Vertex { Pos = a1, UV = new Vector2(0.5f) }); _vertices.Add(new Vertex { Pos = b0, UV = new Vector2(0.5f) });
            _vertices.Add(new Vertex { Pos = b0, UV = new Vector2(0.5f) }); _vertices.Add(new Vertex { Pos = a1, UV = new Vector2(0.5f) }); _vertices.Add(new Vertex { Pos = b1, UV = new Vector2(0.5f) });
        }
        UploadAndDraw();
        GL.Enable(EnableCap.DepthTest);
    }

    private unsafe void UploadAndDraw () {
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _solidTexture);
        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        fixed (Vertex* ptr = _vertices.ToArray())
            GL.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_vertices.Count * sizeof(Vertex)), ptr, BufferUsageARB.StreamDraw);
        GL.DrawArrays(PrimitiveType.Triangles, 0, (uint)_vertices.Count);
        Renderer.Instance.Stats.DrawCallsUI++;
    }

    private void DrawColoredText (string text, float x, float y, int targetWidth, int targetHeight, Vector4 color) {
        _material.shader.Use();
        _material.shader.SetVector3(Shader.uColor, new Vector3(color.X, color.Y, color.Z));
        _material.shader.SetFloat("uAlpha", color.W);
        DrawText(text, x, y, targetWidth, targetHeight, true, new Vector3(color.X, color.Y, color.Z), compositeWithBackground: true);
    }

    private unsafe void DrawPanelRect (float x, float y, float width, float height, Vector4 color) {
        _material.shader.Use();
        _material.shader.SetMatrix4x4(Shader.uProjection, Matrix4x4.CreateOrthographicOffCenter(0, Renderer.Instance.Width, Renderer.Instance.Height, 0, -1f, 1f));
        _material.Apply();
        _material.shader.SetInt("uCompositeWithBackground", 0);
        _material.shader.SetVector3(Shader.uColor, new Vector3(color.X, color.Y, color.Z));
        _material.shader.SetFloat("uAlpha", color.W);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindTexture(TextureTarget.Texture2D, _solidTexture);
        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        _vertices.Clear();
        Vector2 uv = new(0.5f);
        Vector2 a = new(x, y), b = new(x + width, y), c = new(x + width, y + height), d = new(x, y + height);
        _vertices.Add(new Vertex { Pos = a, UV = uv }); _vertices.Add(new Vertex { Pos = b, UV = uv }); _vertices.Add(new Vertex { Pos = c, UV = uv });
        _vertices.Add(new Vertex { Pos = a, UV = uv }); _vertices.Add(new Vertex { Pos = c, UV = uv }); _vertices.Add(new Vertex { Pos = d, UV = uv });
        UploadAndDraw();
        _material.shader.SetFloat("uAlpha", 1f);
    }
}
