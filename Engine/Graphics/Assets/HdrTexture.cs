using Newtonsoft.Json;
using Silk.NET.OpenGL;

namespace Engine.Graphics;


/// GPU texture wrapper for an HDR (equirectangular) image
public class HdrTexture : IAsset<HdrTexture> {

    public string Name { get; set; } = string.Empty;
    [Readonly] public long Id { get; set; }
    [Hide] public string? Path { get; set; }

    public float Exposure = 1f;

    
    [Readonly, JsonIgnore] public uint Handle { get; private set; }
    [Readonly, JsonIgnore] public int Width { get; private set; }
    [Readonly, JsonIgnore] public int Height { get; private set; }

    public void Bind (TextureUnit unit = TextureUnit.Texture0) {
        Renderer.GL.ActiveTexture(unit);
        Renderer.GL.BindTexture(TextureTarget.Texture2D, Handle);
    }


    public void Save (string path) {
        //Path = path;
        Json.Write(Dirs.ResolveAssetWritePath(path), this);
    }

    public static HdrTexture Load (string path, int part = 100) {
        Gfx gl = Renderer.GL;
        HdrLoader.Load(path, out float[] data, out int width, out int height);

        HdrTexture tex = new HdrTexture {
            Name = System.IO.Path.GetFileName(path),
            Width = width,
            Height = height,
            Path = path,
        };
        //float max = 0f; double sum = 0; int over = 0;
        //for (int i = 0; i < data.Length; i += 3) {
        //    float l = data[i]*0.2126f + data[i + 1]*0.7152f + data[i + 2]*0.0722f;
        //    if (max < l) max = l;
        //    if (1000f < l) over++;
        //    sum += l;
        //}
        //Log.log($"{tex.Name}: maxLum={max}, meanLum={sum/(width*height)}, texels>1000={over}", LogType.info);

        tex.Handle = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, tex.Handle);

        unsafe {
            fixed (float* d = data) {
                gl.TexImage2D(TextureTarget.Texture2D, level: 0, InternalFormat.Rgb32f, (uint)width, (uint)height,
                    border: 0, PixelFormat.Rgb, PixelType.Float, d);
            }
        }

        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.LinearMipmapLinear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.Repeat);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);

        gl.GenerateMipmap(TextureTarget.Texture2D);

        gl.BindTexture(TextureTarget.Texture2D, 0);

        return tex;
    }



    public void Dispose () {
        Renderer.GL.DeleteTexture(Handle);
    }

}
