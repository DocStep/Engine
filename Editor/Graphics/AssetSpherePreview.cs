using Engine;
using Engine.Graphics;
using static Engine.Graphics.Shader;

using GLEnum = Silk.NET.OpenGL.GLEnum;
using InternalFormat = Silk.NET.OpenGL.InternalFormat;
using PixelFormat = Silk.NET.OpenGL.PixelFormat;
using PixelType = Silk.NET.OpenGL.PixelType;
using TextureParameterName = Silk.NET.OpenGL.TextureParameterName;
using TextureTarget = Silk.NET.OpenGL.TextureTarget;
using TextureUnit = Silk.NET.OpenGL.TextureUnit;

namespace Editor.Graphics;

/// <summary>
/// Sphere thumbnails for Material and Shader assets: the asset rendered on a smooth sphere
/// under a fixed sun, so colour, smoothness, metallic and custom shader effects are visible
/// in the Explorer grid and the Inspector at a glance.
///
/// The UI only ever requests a path; rendering happens in <see cref="RenderPending"/> from
/// <c>RendererEditor.RenderAdditionalViews</c>, i.e. outside the ImGui frame and after the
/// main views finished. One shared post stack renders into its own output texture, whose
/// pixels are copied into a small per-asset texture — so a grid full of materials shows all
/// of their thumbnails at once instead of sharing one image.
/// </summary>
public static class AssetSpherePreview {

    /// <summary>Rendered thumbnail edge; the UI scales it down to the row/cell size.</summary>
    private const int Size = 128;
    private const int MaxRendersPerFrame = 2;
    private const int MaxCached = 128;
    /// <summary>Fraction of the thumbnail half-height the sphere silhouette covers.</summary>
    private const float Fill = 0.94f;

    private sealed class Thumb {
        public uint Texture;
        public DateTime Stamp;
        public int LastUsed;
    }

    private static readonly Dictionary<string, Thumb> thumbs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<(string path, DateTime stamp)> pending = new();
    private static readonly HashSet<string> queued = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<RenderData> items = new(1);
    private static readonly PreviewCamera camera = new();
    private static PostProcessStack? stack;
    private static PostProcessStack? postStack;
    private static int frameCounter;

    /// <summary>True when the path is an asset that gets a sphere thumbnail.</summary>
    public static bool IsPreviewable (string path) {
        string extension = Path.GetExtension(path);
        return string.Equals(extension, ".mat", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".shader", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Thumbnail texture for an asset, or 0 while it is still being rendered. Queues a render
    /// when the asset is new or its source file changed, and keeps serving the previous image
    /// until the new one arrives so the grid does not flicker.
    /// </summary>
    public static uint TextureFor (string path) {
        DateTime stamp = StampOf(path);
        if (thumbs.TryGetValue(path, out Thumb? thumb) && thumb.Stamp == stamp) {
            thumb.LastUsed = ++frameCounter;
            return thumb.Texture;
        }

        Request(path, stamp);
        return thumb?.Texture ?? 0;
    }

    private static void Request (string path, DateTime stamp) {
        if (!queued.Add(path)) return;
        pending.Enqueue((path, stamp));
    }

    /// <summary>Renders queued thumbnails. Returns true when it drew, so the caller can rebind
    /// the editor's output framebuffer afterwards.</summary>
    public static bool RenderPending () {
        if (pending.Count == 0) return false;
        if (Engine.Graphics.Renderer.Instance is null || Engine.Graphics.Renderer.GL is null) return false;
        if (AssetsEngine._mesh_Sphere?.Data is null) return false;

        EnsureStack();
        if (stack is null) return false;

        int rendered = 0;
        while (pending.Count > 0 && rendered < MaxRendersPerFrame) {
            (string path, DateTime stamp) = pending.Dequeue();
            queued.Remove(path);

            Material? material = LoadMaterial(path);
            if (material is null) {
                /// Remember the failure against the current stamp so the lookup is not
                /// retried every frame; dropping the file in again re-requests it.
                thumbs[path] = thumbs.TryGetValue(path, out Thumb? existing)
                    ? existing
                    : new Thumb { Stamp = stamp };
                continue;
            }

            RenderMaterial(path, material, out PostProcessStack usedStack);
            Capture(usedStack, path, stamp);
            rendered++;
        }

        EvictOldThumbs();
        return 0 < rendered;
    }

    private static void EnsureStack () {
        if (stack is not null) return;

        /// Same chain as the game view: scene HDR → tonemap → FXAA (LDR). The static quad
        /// VAO belongs to the stack, so exactly one thumbnail stack is ever created.
        stack = new PostProcessStack {
            Tonemap = new PostProcessPass(AssetsEngine._mat_Tonemap) {
                OnApply = shader => {
                    shader.SetFloat(uExposure, 1f);
                    shader.SetInt(uTonemapMode, (int)TonemapMode.None);
                },
            },
        };
        stack.Effects.Add(new PostProcessPass(AssetsEngine._mat_Fxaa) { Ldr = true, });
    }

    /// <summary>
    /// Second stack for fullscreen (post-processing) shaders. Their vertex shader builds a
    /// fullscreen triangle from <c>gl_VertexID</c> and ignores the mesh, so drawing the sphere
    /// with one produced the broken black triangle in the Explorer. Instead the sphere is
    /// rendered normally and the asset runs as a post pass over it, exactly like in the game.
    /// </summary>
    private static void EnsurePostStack () {
        if (postStack is not null) return;
        postStack = new PostProcessStack {
            Tonemap = new PostProcessPass(AssetsEngine._mat_Tonemap) {
                OnApply = shader => {
                    shader.SetFloat(uExposure, 1f);
                    shader.SetInt(uTonemapMode, (int)TonemapMode.None);
                },
            },
        };
    }

    /// <summary>True when the asset is a fullscreen (post-processing) effect: its material or
    /// shader JSON references the gl_VertexID <c>Fullscreen_Vertex.shader</c>. Rendering one on
    /// the sphere drew the half-screen triangle as the thumbnail (the broken Bloom_* icons).</summary>
    private static bool IsFullscreenAsset (string path) {
        string extension = Path.GetExtension(path);
        if (!string.Equals(extension, ".mat", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, ".shader", StringComparison.OrdinalIgnoreCase))
            return false;
        try {
            string text = File.ReadAllText(Dirs.ResolveAssetPath(path));
            return text.Contains("Fullscreen_Vertex.shader", StringComparison.OrdinalIgnoreCase);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    private static void RenderMaterial (string path, Material material, out PostProcessStack usedStack) {
        EnsureStack();

        bool fullscreen = IsFullscreenAsset(path);
        if (fullscreen) EnsurePostStack();
        usedStack = fullscreen ? postStack! : stack!;

        items.Clear();
        items.Add(new RenderData {
            model = Matrix4x4.Identity,
            /// A fullscreen shader ignores the mesh entirely; the scene behind it is a lit
            /// sphere so the effect has real content to work on.
            mesh = AssetsEngine._mesh_Sphere!,
            material = fullscreen ? AssetsEngine._mat_Lit : material,
            primitiveType = AssetsEngine._mesh_Sphere!.Data!.PrimitiveType,
        });

        if (fullscreen) {
            postStack!.Effects.Clear();
            postStack.Effects.Add(new PostProcessPass(material) {
                OnApply = shader => shader.SetVector2(uTexelSize, new Vector2(1f/Size, 1f/Size)),
            });
        }

        FrameSphere();

        /// Neutral ambient + one fixed sun: the asset must read the same whatever the scene's
        /// lighting looks like, and the sun gives the sphere a lit side and a shaded side.
        AmbientMode previousAmbient = Lighting.Ambient;
        Vector3 previousAmbientColor = Lighting.AmbientColor;
        float previousAmbientIntensity = Lighting.AmbientIntensity;
        Lighting.Ambient = AmbientMode.Color;
        Lighting.AmbientColor = new Vector3(0.30f, 0.32f, 0.36f);
        Lighting.AmbientIntensity = 0.55f;

        bool previousPreviewSun = Lighting.PreviewSunEnabled;
        Lighting.PreviewSunEnabled = true;

        Gfx gl = Engine.Graphics.Renderer.GL;
        try {
            /// Material previews: no sky, and the scene target's clear is the only alpha
            /// behind the sphere. Clearing it transparent floats the thumbnail over the panel
            /// instead of inking an opaque black square. Fullscreen effects cover every pixel
            /// anyway, so they get a quiet studio backdrop for the sphere they run over.
            gl.ClearColor(0f, 0f, 0f, 0f);
            if (fullscreen) gl.ClearColor(0.055f, 0.06f, 0.075f, 1f);
            Engine.Graphics.Renderer.Instance.RenderItemsView(usedStack, camera, items, Size, Size, drawSky: false);
        } finally {
            gl.ClearColor(Constants.clearColor.X, Constants.clearColor.Y, Constants.clearColor.Z, 1f);
            Lighting.PreviewSunEnabled = previousPreviewSun;
            Lighting.Ambient = previousAmbient;
            Lighting.AmbientColor = previousAmbientColor;
            Lighting.AmbientIntensity = previousAmbientIntensity;
        }
    }

    /// <summary>
    /// Places the preview camera so the sphere fills almost the whole thumbnail. For a sphere
    /// of radius r at distance d the silhouette half-angle is asin(r/d); its screen radius is
    /// tan of that over tan(halfFov), which should cover <see cref="Fill"/> of the frame's
    /// half-height.
    /// </summary>
    private static void FrameSphere () {
        Mesh mesh = AssetsEngine._mesh_Sphere!;
        Vector3 min = mesh.LocalAABB.Min;
        Vector3 max = mesh.LocalAABB.Max;
        /// Half the largest extent — the sphere's own radius. The AABB diagonal is the
        /// circumscribed radius (√3 larger), and framing with it left the sphere at about
        /// half the tile.
        float radius = MathF.Max(0.5f * MathF.Max(max.X - min.X, MathF.Max(max.Y - min.Y, max.Z - min.Z)), 1e-4f);
        float halfFov = camera.FOV * (MathF.PI / 180f) * 0.5f;

        camera.Center = (min + max) * 0.5f;
        camera.Distance = radius / MathF.Sin(MathF.Atan(MathF.Tan(halfFov) * Fill));
    }

    private static unsafe void Capture (PostProcessStack source, string path, DateTime stamp) {
        Gfx gl = Engine.Graphics.Renderer.GL;
        byte[] pixels = new byte[Size*Size*4];

        gl.BindTexture(TextureTarget.Texture2D, source.OutputTexture);
        fixed (byte* buffer = pixels)
            gl.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.UnsignedByte, buffer);
        gl.BindTexture(TextureTarget.Texture2D, 0);

        if (!thumbs.TryGetValue(path, out Thumb? thumb)) {
            thumb = new Thumb();
            thumbs[path] = thumb;
        }
        if (thumb.Texture == 0) thumb.Texture = gl.GenTexture();

        gl.BindTexture(TextureTarget.Texture2D, thumb.Texture);
        fixed (byte* buffer = pixels) {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, Size, Size, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, buffer);
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        gl.BindTexture(TextureTarget.Texture2D, 0);

        thumb.Stamp = stamp;
        thumb.LastUsed = ++frameCounter;
    }

    private static Material? LoadMaterial (string path) {
        try {
            if (path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)) {
                Shader? shader = Assets.Load<Shader>(path);
                return shader is null ? null : new Material(shader);
            }
            return Assets.Load<Material>(path);
        } catch (Exception exception) {
            Log.log($"Could not render thumbnail for '{path}': {exception.Message}", LogType.warning);
            return null;
        }
    }

    private static DateTime StampOf (string path) {
        try {
            return File.GetLastWriteTimeUtc(path);
        } catch (IOException) {
            return DateTime.MinValue;
        }
    }

    private static void EvictOldThumbs () {
        if (thumbs.Count <= MaxCached) return;

        string? oldest = null;
        int oldestUse = int.MaxValue;
        foreach ((string path, Thumb thumb) in thumbs) {
            if (thumb.LastUsed < oldestUse) {
                oldestUse = thumb.LastUsed;
                oldest = path;
            }
        }
        if (oldest is not null && thumbs.Remove(oldest, out Thumb? evicted) && evicted.Texture != 0)
            Engine.Graphics.Renderer.GL.DeleteTexture(evicted.Texture);
    }

    /// <summary>Fixed three-quarter view, orbited around the mesh centre at the framed distance.</summary>
    private sealed class PreviewCamera : Camera {
        public Vector3 Center;
        public float Distance = 2f;

        public PreviewCamera () {
            Near = 0.02f;
            Far = 100f;
        }

        public override Vector3 CameraPos =>
            Center + Vector3.Normalize(new Vector3(0.9f, 0.75f, 2.4f)) * Distance;

        public override Matrix4x4 GetViewMatrix () =>
            Matrix4x4.CreateLookAtLeftHanded(CameraPos, Center, Vector3.UnitY);
    }
}
