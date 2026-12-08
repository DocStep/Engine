using System.IO.Compression;
using Silk.NET.OpenGL;
using Engine.Graphics;

namespace Engine;

/// <summary>
/// Captures the default framebuffer into a PNG. Used by the benchmark harness
/// (ENGINE_SHOT=&lt;path&gt;) to check the demo scene and ray tracer without a human at the screen.
/// </summary>
public static class Screenshot {

    /// <summary>
    /// Called from Bench before the buffers swap, so the back buffer holds this frame.
    /// ENGINE_SHOT_SOURCE=output reads the post-process output texture instead, which is the
    /// clean scene view in editor mode (no docked panels covering it).
    /// </summary>
    public static bool Capture (string path) {
        Gfx gl = Graphics.Renderer.GL;
        bool output = Environment.GetEnvironmentVariable("ENGINE_SHOT_SOURCE") == "output";

        int width = output ? Graphics.Renderer.Instance.Width : Windows.Window.Size.X;
        int height = output ? Graphics.Renderer.Instance.Height : Windows.Window.Size.Y;
        if (width <= 0 || height <= 0) return false;

        byte[] rgba = new byte[width*height*4];
        if (output) {
            gl.BindTexture(TextureTarget.Texture2D, Graphics.Renderer.Instance.PostProcess.OutputTexture);
            unsafe {
                fixed (byte* p = rgba) {
                    gl.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                }
            }
            gl.BindTexture(TextureTarget.Texture2D, 0);
        } else {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
            gl.ReadBuffer(ReadBufferMode.Back);
            unsafe {
                fixed (byte* p = rgba) {
                    gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                }
            }
            gl.ReadBuffer(ReadBufferMode.Back);
        }

        try {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            WritePng(path, rgba, width, height);
            log($"screenshot {width}x{height} -> {path}");
            return true;
        } catch (Exception exception) {
            log("screenshot failed: " + exception.Message);
            return false;
        }
    }

    private static void log (string message) => Log.log(message);

    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    private static void WritePng (string path, byte[] rgba, int width, int height) {
        int stride = width*3;
        byte[] raw = new byte[(stride + 1)*height];
        for (int y = 0; y < height; y++) {
            int sourceRow = (height - 1 - y)*width*4; /// GL rows are bottom-up
            int target = y*(stride + 1);
            raw[target] = 0; /// filter: none
            for (int x = 0; x < width; x++) {
                int s = sourceRow + x*4;
                int t = target + 1 + x*3;
                raw[t + 0] = rgba[s + 0];
                raw[t + 1] = rgba[s + 1];
                raw[t + 2] = rgba[s + 2];
            }
        }

        using MemoryStream compressed = new();
        /// zlib wrapper around the deflate stream (PNG IDAT expects zlib, not raw deflate).
        /// Must be DeflateStream: ZLibStream already emits its own 2-byte zlib header and
        /// trailing Adler32, which would double the header and corrupt the PNG.
        compressed.WriteByte(0x78);
        compressed.WriteByte(0x9C);
        using (DeflateStream deflate = new(compressed, CompressionLevel.Fastest, true)) deflate.Write(raw);

        uint a = 1, b = 0;
        foreach (byte value in raw) {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        uint adler = (b << 16) | a;
        compressed.WriteByte((byte)(adler >> 24));
        compressed.WriteByte((byte)(adler >> 16));
        compressed.WriteByte((byte)(adler >> 8));
        compressed.WriteByte((byte)adler);

        using FileStream file = File.Create(path);
        file.Write(Signature);

        byte[] header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 8;  /// bit depth
        header[9] = 2;  /// color type: truecolor (RGB)
        header[10] = 0; /// compression
        header[11] = 0; /// filter
        header[12] = 0; /// interlace
        WriteChunk(file, "IHDR", header);
        WriteChunk(file, "IDAT", compressed.ToArray());
        WriteChunk(file, "IEND", []);
    }

    private static void WriteChunk (Stream stream, string type, byte[] data) {
        Span<byte> length = stackalloc byte[4];
        WriteBigEndian(length, 0, (uint)data.Length);
        stream.Write(length);

        Span<byte> typeBytes = stackalloc byte[4];
        for (int i = 0; i < 4; i++) typeBytes[i] = (byte)type[i];
        stream.Write(typeBytes);
        stream.Write(data);

        uint crc = Crc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        WriteBigEndian(crcBytes, 0, crc);
        stream.Write(crcBytes);
    }

    private static void WriteBigEndian (Span<byte> destination, int offset, uint value) {
        destination[offset + 0] = (byte)(value >> 24);
        destination[offset + 1] = (byte)(value >> 16);
        destination[offset + 2] = (byte)(value >> 8);
        destination[offset + 3] = (byte)value;
    }

    private static uint[] _crcTable = [];
    private static uint Crc32 (ReadOnlySpan<byte> type, ReadOnlySpan<byte> data) {
        if (_crcTable.Length == 0) {
            _crcTable = new uint[256];
            for (uint n = 0; n < 256; n++) {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                _crcTable[n] = c;
            }
        }
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in type) crc = _crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        foreach (byte value in data) crc = _crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

}
