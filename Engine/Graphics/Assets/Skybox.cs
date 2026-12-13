using Silk.NET.OpenGL;

namespace Engine.Graphics;

public enum SkyMode {
    Texture = 0,
    Hdr = 1,
    Baked = 2,
}


public class Skybox : IDisposable {
    public Skybox (Texture? texture) {
        _emptyVao = Renderer.GL.GenVertexArray();
        SetTexture(texture);
    }
    public Skybox (HdrTexture? texture) {
        _emptyVao = Renderer.GL.GenVertexArray();
        SetTextureHdr(texture);
    }

    public SkyMode mode = SkyMode.Texture;

    [Hide] public Texture? Texture { get; private set; } = null;
    [Hide] public HdrTexture? HdrTexture { get; private set; } = null;
    [Hide] public SHAmbientProbe Probe { get; private set; }
    [Readonly] public float MaxLod { get; private set; }
    [Hide] public uint PrefilteredHandle { get; private set; }
    [Hide] private uint _emptyVao;

    public Material? material = null;

    /// <summary>
    /// Fullscreen sky material (procedural or cloud skybox assets). When set through
    /// <see cref="RenderSettings.SkyboxMaterialPath"/>, it is drawn instead of the equirect/HDR
    /// sky; the texture still supplies reflections and ambient lighting.
    /// </summary>
    [Hide] public Material? CustomMaterial = null;
    private string _customMaterialPath = "";

    [Hide, Newtonsoft.Json.JsonIgnore] public uint skyLdrHandle;

    /// Sets an LDR equirect texture (png/jpg) as the display sky. Lighting still comes from the HDR.
    /// The texture is owned by the caller (asset system), so Skybox doesn't dispose it.
    public void SetTexture (Texture? texture) {
        Texture = texture;
        if (texture is null) { mode = HdrTexture is null ? SkyMode.Hdr : SkyMode.Baked; return; }

        mode = SkyMode.Texture;
        if (HdrTexture is null) BuildIbl(texture.Handle, texture.Width, texture.Height); /// no HDR: light from the LDR sky
    }
    public void SetTextureHdr (HdrTexture? hdrTexture) {
        if (hdrTexture is null) return;
        HdrTexture = hdrTexture;
        BuildIbl(hdrTexture.Handle, hdrTexture.Width, hdrTexture.Height);
        BakeSky();
    }

    /// Builds reflections and ambient probe from any equirect GL texture (sRGB8 or float).
    private void BuildIbl (uint sourceHandle, int srcW, int srcH) {
        if (PrefilteredHandle != 0) Renderer.GL.DeleteTexture(PrefilteredHandle);

        PrefilterSkybox(sourceHandle, srcW, srcH, out uint handle, out int mipMaxLod);
        PrefilteredHandle = handle;
        MaxLod = mipMaxLod;

        Vector3[] pixels = ReadPixels(handle, mipMaxLod, out int w, out int h);
        Probe = BuildProbe(pixels, w, h);
    }

    /// Bakes the display sky from the .hdr on disk: exposure + PBR Neutral + sRGB 8-bit.
    /// Call again whenever HdrTexture.Exposure changes.
    public void BakeSky () {
        if (HdrTexture?.Path is null || !File.Exists(HdrTexture.Path)) return;
        Gfx gl = Renderer.GL;

        float[] data;
        int w, h;
        try {
            HdrLoader.Load(HdrTexture.Path, out data, out w, out h, mirrorX: true, maxValue: 0f);
        } catch (Exception e) {
            Log.log($"BakeSky failed for \"{HdrTexture.Path}\": {e.Message}", LogType.warning);
            return;
        }

        byte[] pixels = HdrLoader.BakeLdrAces(data, w, h, HdrTexture.Exposure);

        if (skyLdrHandle != 0) gl.DeleteTexture(skyLdrHandle);
        skyLdrHandle = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, skyLdrHandle);
        unsafe {
            fixed (byte* p = pixels) {
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Srgb8Alpha8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
            }
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.LinearMipmapLinear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.Repeat);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        gl.GenerateMipmap(TextureTarget.Texture2D);
        gl.BindTexture(TextureTarget.Texture2D, 0);
    }


    public void Draw () {
        if (!Constants.renderSkybox) return;

        SyncCustomMaterial();
        if (CustomMaterial is not null) { DrawCustom(); return; }

        if (HdrTexture is null && Texture is null) return;

        /// fall back if the chosen source doesn't exist
        SkyMode m = mode;
        if (m is SkyMode.Texture && Texture is null) m = SkyMode.Baked;
        if (m is SkyMode.Baked && skyLdrHandle == 0) m = SkyMode.Hdr;
        if (m is SkyMode.Hdr && HdrTexture is null) m = SkyMode.Texture;
        if (m is SkyMode.Texture && Texture is null) return;

        material = m == SkyMode.Hdr ? AssetsEngine._mat_SkyboxHdr : AssetsEngine._mat_Skybox;
        if (material is null) return;

        Gfx gl = Renderer.GL;
        gl.Enable(EnableCap.CullFace);
        gl.CullFace(TriangleFace.Front);
        gl.DepthMask(false);
        /// The sky sits exactly on the far plane and is drawn after the opaque pass;
        /// Lequal lets it fill only the pixels no geometry claimed.
        gl.DepthFunc(DepthFunction.Lequal);

        if (m == SkyMode.Texture) Texture!.Bind(TextureUnit.Texture0);
        else if (m == SkyMode.Baked) {
            gl.ActiveTexture(TextureUnit.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, skyLdrHandle);
        } else if (m == SkyMode.Hdr) {
            if (HdrTexture is not null) 
                HdrTexture.Bind(TextureUnit.Texture0);
        }

        material.shader.Use();
        material.Apply();
        if (m == SkyMode.Hdr) {
            if (HdrTexture is not null)
                material.shader.SetFloat(Shader.uExposure, HdrTexture.Exposure);
        }

        gl.BindVertexArray(_emptyVao);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        Renderer.Instance.Stats.DrawCalls++;

        gl.CullFace(TriangleFace.Back);
        gl.DepthMask(true);
        gl.DepthFunc(DepthFunction.Less);
    }

    /// <summary>
    /// Scene sun → custom sky material. A sky shader that declares uSunDirection (towards the
    /// sun), uSunColor and uSunIntensity gets the first enabled sun, so the disc on screen,
    /// the cloud lighting and the shadows all agree. Scaled up: sky values are HDR and the
    /// scene sun intensity is ~1, the disc wants to bloom well above the sky gradient.
    /// </summary>
    private static void FeedSun (Shader shader) {
        SunLight? sun = null;
        foreach (SunLight candidate in Lighting.SunLights) {
            if (!candidate.Enabled) continue;
            sun = candidate;
            break;
        }
        if (sun is null) {
            /// No active sun: park the disc at zero instead of leaving the shader's default
            /// (or the last sun's) intensity, which drew a sun that the scene does not have.
            if (shader.ActiveUniforms.ContainsKey("uSunIntensity")) shader.SetFloat("uSunIntensity", 0f);
            if (shader.ActiveUniforms.ContainsKey("uDrawSunDisk")) shader.SetFloat("uDrawSunDisk", 0f);
            return;
        }

        /// SunLights store the direction the light travels; the sky needs the direction to it.
        Vector3 toSun = -Mathf.QuaternionToDirection(sun.Rotation);
        toSun = 0.0001f < toSun.LengthSquared() ? Vector3.Normalize(toSun) : Vector3.UnitY;

        const float intensityScale = 12f;
        if (shader.ActiveUniforms.ContainsKey("uSunDirection")) shader.SetVector3("uSunDirection", toSun);
        if (shader.ActiveUniforms.ContainsKey("uSunColor")) shader.SetVector3("uSunColor", sun.Color);
        if (shader.ActiveUniforms.ContainsKey("uSunIntensity")) shader.SetFloat("uSunIntensity", sun.Intensity*intensityScale);
        /// The Sun light's disc toggle; skies without the uniform simply always draw it.
        if (shader.ActiveUniforms.ContainsKey("uDrawSunDisk")) shader.SetFloat("uDrawSunDisk", sun.DrawSunDisk ? 1f : 0f);
    }

    /// <summary>
    /// Keeps <see cref="CustomMaterial"/> in sync with the Graphics tab's skybox material
    /// setting. Loading is cached on the path, so this costs one string compare per frame.
    /// </summary>
    private void SyncCustomMaterial () {
        string path = Renderer.Instance?.Settings?.SkyboxMaterialPath ?? "";
        if (string.Equals(path, _customMaterialPath, StringComparison.OrdinalIgnoreCase)) return;
        _customMaterialPath = path;
        CustomMaterial = null;
        if (string.IsNullOrWhiteSpace(path)) return;
        try {
            CustomMaterial = Assets.Load<Material>(path);
        } catch (Exception e) {
            Log.log($"Skybox material '{path}' failed to load: {e.Message}", LogType.warning);
        }
    }

    /// <summary>
    /// Draws a custom fullscreen sky material. The sky shaders sample the world direction from
    /// the screen position, so they need the inverse view/projection (same contract as the
    /// built-in skybox material's ApplyCustom), plus uTime for animated skies.
    /// </summary>
    private void DrawCustom () {
        Material skyMaterial = CustomMaterial!;
        Shader shader = skyMaterial.shader;
        Gfx gl = Renderer.GL;

        gl.Enable(EnableCap.CullFace);
        gl.CullFace(TriangleFace.Front);
        gl.DepthMask(false);
        gl.DepthFunc(DepthFunction.Lequal);

        Matrix4x4 view = Renderer.Instance.m4x4_View;
        Matrix4x4 projection = Renderer.Instance.m4x4_Projection;
        Matrix4x4.Invert(view, out view);
        Matrix4x4.Invert(projection, out projection);

        shader.Use();
        shader.SetMatrix4x4(Shader.uView, view);
        shader.SetMatrix4x4(Shader.uProjection, projection);
        if (shader.ActiveUniforms.ContainsKey(Shader.uTime))
            shader.SetFloat(Shader.uTime, (float)Time.time);

        /// The stock Skybox.mat paints the equirect sky it is handed (uTexture). The built-in
        /// path binds that source on unit 0; without the same binding here the sampler reads
        /// whatever texture happened to be left there and the sky goes white/garbage. A custom
        /// material that supplies its own uTexture keeps its own binding.
        if (shader.ActiveUniforms.ContainsKey(Shader.uTexture) && !skyMaterial.textures.ContainsKey(Shader.uTexture))
            BindDisplaySky();

        skyMaterial.Apply();
        /// Custom sky shaders are unlit, so nothing else hands them the scene sun; without
        /// this the painted sun disc never moves when the light rotates.
        FeedSun(shader);

        gl.BindVertexArray(_emptyVao);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        Renderer.Instance.Stats.DrawCalls++;

        gl.CullFace(TriangleFace.Back);
        gl.DepthMask(true);
        gl.DepthFunc(DepthFunction.Less);
    }


    /// <summary>
    /// Binds the display sky (equirect texture, baked LDR or HDR) on texture unit 0, applying
    /// the same fallbacks as <see cref="Draw"/>. Returns false when no display source exists.
    /// </summary>
    private bool BindDisplaySky () {
        SkyMode m = mode;
        if (m is SkyMode.Texture && Texture is null) m = SkyMode.Baked;
        if (m is SkyMode.Baked && skyLdrHandle == 0) m = SkyMode.Hdr;
        if (m is SkyMode.Hdr && HdrTexture is null) m = SkyMode.Texture;

        if (m is SkyMode.Texture && Texture is not null) {
            Texture.Bind(TextureUnit.Texture0);
            return true;
        }
        if (m is SkyMode.Baked && skyLdrHandle != 0) {
            Gfx gl = Renderer.GL;
            gl.ActiveTexture(TextureUnit.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, skyLdrHandle);
            return true;
        }
        if (m is SkyMode.Hdr && HdrTexture is not null) {
            HdrTexture.Bind(TextureUnit.Texture0);
            return true;
        }
        return false;
    }


    public void PrefilterSkybox (uint sourceHandle, int srcW, int srcH, out uint prefilteredHandle, out int maxLod) {
        Gfx gl = Renderer.GL;

        int baseW = srcW, baseH = srcH;
        /// Full mip chain (was capped at 6, which left the roughest reflections under-blurred
        /// for a 2k equirect). The last few levels are tiny, so the extra prefilter cost is small.
        int mipLevels = Math.Min((int)MathF.Floor(MathF.Log2(baseW)) + 1, 12);

        prefilteredHandle = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, prefilteredHandle);
        for (int level = 0; level < mipLevels; level++) {
            int w = Math.Max(1, baseW >> level);
            int h = Math.Max(1, baseH >> level);
            unsafe {
                gl.TexImage2D(TextureTarget.Texture2D, level, InternalFormat.Rgba16f, 
                    (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.Float, null);
            }
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.LinearMipmapLinear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.Repeat);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        /// tells the driver exactly how many levels exist — avoids relying on implicit chain-completeness rules
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, mipLevels - 1); 

        uint fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);

        Shader prefilterShader = AssetsEngine._sh_IBLPrefilter;
        for (int level = 0; level < mipLevels; level++) {
            int w = Math.Max(1, baseW >> level);
            int h = Math.Max(1, baseH >> level);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, prefilteredHandle, level);

            GLEnum fboStatus = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (fboStatus != GLEnum.FramebufferComplete) {
                Log.log($"Prefilter FBO incomplete at level {level}: {fboStatus}", LogType.warning);
                continue;
            }

            gl.Viewport(0, 0, (uint)w, (uint)h);

            float roughness = mipLevels <= 1 ? 0f : (float)level/(mipLevels - 1);

            prefilterShader.Use();
            gl.ActiveTexture(TextureUnit.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, sourceHandle);
            prefilterShader.SetInt(Shader.uEnvMap, 0);
            prefilterShader.SetFloat(Shader.uRoughness, roughness);
            prefilterShader.SetFloat("uResolutionX", srcW);
            prefilterShader.SetFloat("uResolutionY", srcH);
            int samples = roughness < 0.3f ? 128 : roughness < 0.6f ? 512 : 1024;
            prefilterShader.SetInt("uSampleCount", samples); // or SetInt if you have no uint setter
            //prefilterShader.SetFloat("uFireflyClamp", 1000000f);
            gl.BindVertexArray(_emptyVao);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
            Renderer.Instance.Stats.DrawCalls++;
        }

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        gl.DeleteFramebuffer(fbo);

        maxLod = mipLevels - 1;
    }


    public static unsafe Vector3[] ReadPixels (uint handle, int level, out int w, out int h) {
        Gfx gl = Renderer.GL;
        gl.BindTexture(TextureTarget.Texture2D, handle);
        gl.GetTexLevelParameter(TextureTarget.Texture2D, level, GetTextureParameter.TextureWidth, out w);
        gl.GetTexLevelParameter(TextureTarget.Texture2D, level, GetTextureParameter.TextureHeight, out h);

        float[] data = new float[w*h*4];
        fixed (float* p = data) {
            gl.GetTexImage(TextureTarget.Texture2D, level, PixelFormat.Rgba, PixelType.Float, p);
        }

        Vector3[] pixels = new Vector3[w*h];
        for (int i = 0; i < pixels.Length; i++) {
            pixels[i] = new Vector3(data[i*4], data[i*4 + 1], data[i*4 + 2]);
        }
        return pixels;
    }

    public static SHAmbientProbe BuildProbe (Vector3[] pixels, int w, int h) {
        ProjectSH(pixels, w, h, out var Ar, out var Br, out var Cr, 0);
        ProjectSH(pixels, w, h, out var Ag, out var Bg, out var Cg, 1);
        ProjectSH(pixels, w, h, out var Ab, out var Bb, out var Cb, 2);
        return new SHAmbientProbe {
            SHAr = Ar,
            SHAg = Ag,
            SHAb = Ab,
            SHBr = Br,
            SHBg = Bg,
            SHBb = Bb,
            SHC = new Vector4(Cr.X, Cg.X, Cb.X, 1f),
            Intensity = 1f
        };
    }

    /// pixels: equirect RGB (use a low mip, e.g. 64x32), y is up, same mapping as SampleSphericalMap
    public static void ProjectSH (Vector3[] pixels, int w, int h, out Vector4 A, out Vector4 B, out Vector3 C, int channel) {
        Span<float> L = stackalloc float[9];
        L.Clear();
        for (int j = 0; j < h; j++) {
            float lat = ((j + 0.5f)/h - 0.5f)*MathF.PI;
            float dOmega = MathF.Cos(lat)*(MathF.PI/h)*(2f*MathF.PI/w);
            for (int i = 0; i < w; i++) {
                float phi = ((i + 0.5f)/w - 0.5f)*2f*MathF.PI;
                float x = MathF.Cos(lat)*MathF.Cos(phi);
                float y = MathF.Sin(lat);
                float z = -MathF.Cos(lat)*MathF.Sin(phi);
                Vector3 p = pixels[j*w + i];
                float c = channel == 0 ? p.X : channel == 1 ? p.Y : p.Z;
                float wgt = c*dOmega;
                L[0] += wgt*0.282095f;
                L[1] += wgt*0.488603f*y;
                L[2] += wgt*0.488603f*z;
                L[3] += wgt*0.488603f*x;
                L[4] += wgt*1.092548f*x*y;
                L[5] += wgt*1.092548f*y*z;
                L[6] += wgt*0.315392f*(3f*z*z - 1f);
                L[7] += wgt*1.092548f*x*z;
                L[8] += wgt*0.546274f*(x*x - y*y);
            }
        }
        const float a1 = 2f/3f, a2 = 0.25f;   /// cosine lobe factors divided by PI
        A = new Vector4(a1*L[3]*0.488603f, a1*L[1]*0.488603f, a1*L[2]*0.488603f, L[0]*0.282095f - a2*L[6]*0.315392f);
        B = new Vector4(a2*L[4]*1.092548f, a2*L[5]*1.092548f, a2*L[6]*0.315392f*3f, a2*L[7]*1.092548f);
        C = new Vector3(a2*L[8]*0.546274f);
    }


    public void Dispose () {
        if (PrefilteredHandle != 0) Renderer.GL.DeleteTexture(PrefilteredHandle);
        if (skyLdrHandle != 0) Renderer.GL.DeleteTexture(skyLdrHandle);
        Renderer.GL.DeleteVertexArray(_emptyVao);
    }

}