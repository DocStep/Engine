using ImGuiNET;

using System.Diagnostics.CodeAnalysis;
using Engine.Graphics;
using StbImageSharp;
using GLEnum = Silk.NET.OpenGL.GLEnum;
using InternalFormat = Silk.NET.OpenGL.InternalFormat;
using PixelFormat = Silk.NET.OpenGL.PixelFormat;
using PixelType = Silk.NET.OpenGL.PixelType;
using TextureParameterName = Silk.NET.OpenGL.TextureParameterName;
using TextureTarget = Silk.NET.OpenGL.TextureTarget;
using TextureUnit = Silk.NET.OpenGL.TextureUnit;

namespace Editor.Graphics;

/// <summary>
/// Asset icons. Each icon kind can come from an image file in <c>Editor/src/Icons/&lt;kind&gt;.png</c>,
/// which makes the icon set replaceable without touching code; kinds without a file fall back to
/// the procedural rounded chip with a one-to-three letter type mark, drawn straight into the
/// ImGui draw list (so nothing has to ship for the fallback to work).
/// The Explorer renders icons in list and grid rows, and the inspector draws the same chip in
/// asset slots, so a mesh/material/texture reads the same everywhere.
/// </summary>
public static class AssetIcons {

    private readonly record struct IconStyle (string Kind, string Label, Vector4 Color);

    private static readonly Vector4 MeshColor = new(0.40f, 0.60f, 0.95f, 1f);
    private static readonly Vector4 MaterialColor = new(0.95f, 0.62f, 0.30f, 1f);
    private static readonly Vector4 ShaderColor = new(0.72f, 0.45f, 0.95f, 1f);
    private static readonly Vector4 TextureColor = new(0.30f, 0.82f, 0.72f, 1f);
    private static readonly Vector4 HdrColor = new(0.95f, 0.50f, 0.62f, 1f);
    /// <summary>Neutral grey with only a hint of blue, so scenes don't shout from the list.</summary>
    private static readonly Vector4 SceneColor = new(0.62f, 0.65f, 0.70f, 1f);
    private static readonly Vector4 PrefabColor = new(0.40f, 0.85f, 0.60f, 1f);
    private static readonly Vector4 FontColor = new(0.93f, 0.86f, 0.42f, 1f);
    private static readonly Vector4 AudioColor = new(0.93f, 0.55f, 0.72f, 1f);
    private static readonly Vector4 CodeColor = new(0.62f, 0.72f, 0.85f, 1f);
    private static readonly Vector4 FolderColor = new(0.95f, 0.78f, 0.35f, 1f);
    private static readonly Vector4 OtherColor = new(0.60f, 0.60f, 0.65f, 1f);

    /// <summary>Icon style for a file path or directory.</summary>
    public static (string label, Vector4 color) StyleOf (string path) {
        IconStyle style = Style(path);
        return (style.Label, style.Color);
    }

    private static IconStyle Style (string path) {
        if (Directory.Exists(path)) return new("folder", "DIR", FolderColor);

        string name = Path.GetFileName(path);
        if (name.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase)) return new("prefab", "P", PrefabColor);

        return Path.GetExtension(name).ToLowerInvariant() switch {
            ".mat" => new("material", "M", MaterialColor),
            ".shader" or ".glsl" or ".vert" or ".frag" => new("shader", "S", ShaderColor),
            ".fbx" or ".obj" => new("mesh", "3D", MeshColor),
            ".hdr" or ".hdrf" => new("hdr", "HD", HdrColor),
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tga" => new("texture", "T", TextureColor),
            ".json" => new("scene", "SC", SceneColor),
            ".ttf" => new("font", "F", FontColor),
            ".wav" or ".mp3" => new("audio", "A", AudioColor),
            ".cs" => new("code", "C", CodeColor),
            _ => new("other", "?", OtherColor),
        };
    }

    /// <summary>Short type mark for a path, e.g. the "S" in a shader icon.</summary>
    public static string LabelOf (string path) => StyleOf(path).label;

    /// <summary>Draws an icon filling the given screen rect.</summary>
    public static unsafe void Draw (Vector2 min, Vector2 max, string path) {
        IconStyle style = Style(path);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();

        if (IconTexture(style.Kind) is { } texture && texture != 0) {
            draw.AddImage((nint)texture, min, max);
            return;
        }

        DrawProcedural(draw, min, max, style.Label, style.Color);
    }

    private static void DrawProcedural (ImDrawListPtr draw, Vector2 min, Vector2 max, string label, Vector4 color) {
        float size = MathF.Min(max.X - min.X, max.Y - min.Y);
        float rounding = MathF.Max(2f, size*0.18f);
        draw.AddRectFilled(min, max, ImGui.GetColorU32(color), rounding);
        /// A darker inner panel keeps the chip readable on the selected-row highlight.
        draw.AddRectFilled(min + new Vector2(1f, 1f), max - new Vector2(1f, 1f),
            ImGui.GetColorU32(color * new Vector4(1f, 1f, 1f, 0.88f)), MathF.Max(1f, rounding - 1f));

        float fontSize = MathF.Max(9f, size*0.42f);
        Vector2 textSize = ImGui.CalcTextSize(label)* (fontSize/ImGui.GetFontSize());
        Vector2 textPos = new(
            min.X + ((max.X - min.X) - textSize.X)*0.5f,
            min.Y + ((max.Y - min.Y) - textSize.Y)*0.5f);
        draw.AddText(ImGui.GetFont(), fontSize, textPos, ImGui.GetColorU32(new Vector4(0.05f, 0.05f, 0.08f, 0.92f)), label);
    }

    /// <summary>Draws a chip centred vertically on a row's screen position, and returns the
    /// offset from the row's left edge to where the row text should start.</summary>
    public static float DrawRowIcon (Vector2 rowMin, float rowHeight, string path) {
        /// Inset from the row edge so the chip does not read as clipped by the pane border.
        const float inset = 5f;
        float iconSize = MathF.Min(18f, rowHeight - 4f);
        Vector2 min = new(rowMin.X + inset, rowMin.Y + (rowHeight - iconSize)*0.5f);
        Draw(min, min + new Vector2(iconSize, iconSize), path);
        return inset + iconSize + 7f;
    }

    /// <summary>Loaded PNG overrides by kind; null marks a kind with no file, so the lookup
    /// (and the failed decode) happens once.</summary>
    private static readonly Dictionary<string, nint?> iconTextures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Looks up <c>&lt;kind&gt;.png</c>. The editor copies its <c>src/</c> next to the build
    /// output, so the shipped location is <c>&lt;base&gt;/src/Icons</c>; the source tree itself
    /// is also checked so a running-from-source editor sees a newly dropped icon without a
    /// rebuild, and <c>ENGINE_EDITOR_ICONS</c> points at a fully custom set.
    /// </summary>
    private static string? FindIconFile (string kind) {
        string fileName = kind + ".png";
        List<string> candidates = new(4);

        string? custom = Environment.GetEnvironmentVariable("ENGINE_EDITOR_ICONS");
        if (!string.IsNullOrWhiteSpace(custom)) candidates.Add(custom);

        /// The game hosts the editor, so its Dirs.Root is the game project — the icons were
        /// copied next to the executable there.
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "src", "Icons"));
        candidates.Add(Path.Combine(Dirs.Root, "src", "Icons"));
        /// Running from a project's bin: walk up to the engine repo and use its Editor/src.
        for (DirectoryInfo? directory = new(Dirs.Root); directory is not null; directory = directory.Parent) {
            string sourceIcons = Path.Combine(directory.FullName, "Editor", "src", "Icons");
            if (Directory.Exists(sourceIcons)) {
                candidates.Add(sourceIcons);
                break;
            }
        }
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            string sourceIcons = Path.Combine(directory.FullName, "Editor", "src", "Icons");
            if (Directory.Exists(sourceIcons)) {
                candidates.Add(sourceIcons);
                break;
            }
        }

        foreach (string directory in candidates) {
            string file = Path.Combine(directory, fileName);
            if (File.Exists(file)) return file;
        }
        return null;
    }

    [SuppressMessage("Design", "CA1031", Justification = "A broken icon file must fall back, never take the editor down.")]
    private static unsafe nint? IconTexture (string kind) {
        if (iconTextures.TryGetValue(kind, out nint? cached)) return cached;

        nint? result = null;
        try {
            string? file = FindIconFile(kind);
            if (file is not null && Engine.Graphics.Renderer.GL is { } gl) {
                using FileStream stream = File.OpenRead(file);
                ImageResult image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
                if (0 < image.Width && 0 < image.Height && image.Width*image.Height*4 <= image.Data.Length) {
                    uint handle = gl.GenTexture();
                    gl.ActiveTexture(TextureUnit.Texture0);
                    gl.BindTexture(TextureTarget.Texture2D, handle);
                    fixed (byte* data = image.Data) {
                        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)image.Width,
                            (uint)image.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, data);
                    }
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
                    gl.BindTexture(TextureTarget.Texture2D, 0);
                    result = (nint)handle;
                }
            }
        } catch (Exception exception) {
            Log.log($"Editor icon '{kind}' could not be loaded, using the generated chip: {exception.Message}", LogType.warning);
        }

        iconTextures[kind] = result;
        return result;
    }
}
