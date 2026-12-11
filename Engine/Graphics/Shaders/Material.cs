using System.Linq;
using Newtonsoft.Json;

namespace Engine.Graphics;

public enum RenderPass {
    Opaque,
    Transparent,
    Gizmo,
    UI,
}
public enum RenderFace {
    Front,
    Back,
    Both,
}


public class Material : IAsset<Material>, IOnLoaded {
    [JsonConstructor]
    public Material () { }
    public void OnLoaded () {
        CoerceLoaded();
        RestoreTextures();
        FillDefaults();
        /// The file name is a material's real identity; the stored Name used to drift from it
        /// (usually still "Material"), which made asset slots and previews misleading.
        if (Path is { Length: > 0 } loadedPath) Name = System.IO.Path.GetFileNameWithoutExtension(loadedPath);
    }

    private void RestoreTextures () {
        foreach ((string name, Texture texture) in textures.ToArray()) {
            if (string.IsNullOrWhiteSpace(texture.Path)) continue;
            textures[name] = Assets.Load<Texture>(texture.Path)
                ?? throw new FileNotFoundException($"Material texture not found: {texture.Path}", texture.Path);
        }
    }
    public Material (Shader shader) {
        this.shader = shader;
        Name = shader.Name;
        FillDefaults();
    }
    public Material (Material material) {
        Name = material.Name;
        shader = material.shader;
        Pass = material.Pass;
        Face = material.Face;
        DepthTest = material.DepthTest;
        DepthWrite = material.DepthWrite;
        uniforms = new Dictionary<string, object>(material.uniforms); /// values are immutable (int/float/vectors)
        textures = new Dictionary<string, Texture>(material.textures);
    }
    public Material Clone () => new Material(this);

    public string Name { get; set; } = nameof(Material);
    /// <summary>Runtime identity only — never persisted. Every .mat on disk read 0, because
    /// the value is assigned at runtime and the file name is the real identity.</summary>
    [JsonIgnore, Hide] public long Id { get; set; }
    [Hide] public string? Path { get; set; }

    [Hide] public Shader shader = null!;

    [JsonIgnore, Hide] private static int _nextId = 0;
    [JsonIgnore, Readonly] public readonly int Id_Renderer = System.Threading.Interlocked.Increment(ref _nextId);

    [JsonIgnore, Hide] public bool Dirty = true;
    [JsonIgnore, Hide] private int _appliedGeneration = -1;
    [JsonIgnore, Hide] private static Material? _lastApplied;
    [JsonIgnore, Hide] private bool IsUpToDate => _lastApplied == this && !Dirty && _appliedGeneration == shader.Generation;
    [JsonIgnore, Hide] private int _syncedGeneration = -1;

    /// Render State
    public RenderPass Pass = RenderPass.Opaque;
    public RenderFace Face = RenderFace.Front;
    //public bool Opaque = true;
    public bool DepthTest = true;
    public bool DepthWrite = true;

    /// Clone() needs to reassign new instances
    [Raw] public Dictionary<string, object> uniforms = new();
    [Raw] public Dictionary<string, Texture> textures = new();


    public void Apply () {
        if (_syncedGeneration != shader.Generation) {
            FillDefaults();
            _syncedGeneration = shader.Generation;
            Dirty = true;
        }
        if (!IsUpToDate) {
            ApplyUniforms();
            Dirty = false;
            _appliedGeneration = shader.Generation;
            _lastApplied = this;
        }
        ApplyTextures();
        ApplyCustom();
    }

    /// Scalar and vector uniforms. Skipped when nothing changed.
    protected virtual void ApplyUniforms () {
        foreach (var kv in uniforms) UploadUniform(shader, kv.Key, kv.Value);
    }

    /// Always runs: texture units are global GL state and other passes overwrite them.
    protected virtual void ApplyTextures () {
        foreach (var kv in textures) shader.SetTexture(kv.Key, kv.Value);

        /// Presence flags follow the texture dictionary, so assigning or clearing a slot in
        /// the inspector flips them without a separate uniform edit. Without this a material
        /// copied from a file with uNormalMap already bound but uHasNormalMap = 0 sampled
        /// nothing, and a cleared uTexture kept multiplying by its last bound texture.
        SyncPresenceFlag(Shader.uTexture, Shader.uHasTexture);
        SyncPresenceFlag(Shader.uNormalMap, Shader.uHasNormalMap);
    }

    private void SyncPresenceFlag (string textureName, string flag) {
        if (!shader.ActiveUniforms.ContainsKey(flag)) return;
        int present = textures.ContainsKey(textureName) ? 1 : 0;
        if (uniforms.TryGetValue(flag, out object? current)
            && current is not Newtonsoft.Json.Linq.JObject
            && Convert.ToInt32(current) == present) return;

        uniforms[flag] = present;
        shader.SetInt(flag, present);
    }

    /// Per-draw hook for subclasses. Always runs, even when uniforms were skipped.
    public virtual void ApplyCustom () { }

    /// <summary>
    /// Applies this material's uniforms and textures to a replacement shader (the ambient render
    /// mode draws every lit material through its own program). No caching: the target program is
    /// shared between many materials, so each draw uploads its own values.
    /// </summary>
    public void ApplyTo (Shader target) {
        foreach (var kv in uniforms) UploadUniform(target, kv.Key, kv.Value);
        foreach (var kv in textures) target.SetTexture(kv.Key, kv.Value);
    }

    /// <summary>
    /// Uploads one uniform, accepting the value types the asset loader produces. Newtonsoft
    /// has no float scalar, so a material read from disk holds <c>long</c>/<c>double</c> (and
    /// the vector uniforms of assets loaded outside a scene arrive as <c>JObject</c>). The old
    /// switch matched only exact CLR types and silently dropped everything else: color worked
    /// (it deserializes as a typed <see cref="Vector3"/>) while smoothness, metallic and every
    /// other scalar stayed at the shader's default, so editing them "did nothing".
    /// </summary>
    private static void UploadUniform (Shader target, string name, object value) {
        switch (value) {
            case int i: target.SetInt(name, i); break;
            case float f: target.SetFloat(name, f); break;
            case double d: target.SetFloat(name, (float)d); break;
            case long l: target.SetInt(name, (int)l); break;
            case Vector2 v2: target.SetVector2(name, v2); break;
            case Vector3 v3: target.SetVector3(name, v3); break;
            case Vector4 v4: target.SetVector4(name, v4); break;
            case Newtonsoft.Json.Linq.JObject json: UploadJsonUniform(target, name, json); break;
        }
    }

    /// <summary>Converts a raw JSON value to whatever the target program declares.</summary>
    private static void UploadJsonUniform (Shader target, string name, Newtonsoft.Json.Linq.JObject value) {
        if (!target.ActiveUniforms.TryGetValue(name, out UniformInfo info)) return;
        switch (info.Type) {
            case Silk.NET.OpenGL.UniformType.Int or Silk.NET.OpenGL.UniformType.Bool:
                target.SetInt(name, value.ToObject<int>()); break;
            case Silk.NET.OpenGL.UniformType.Float:
                target.SetFloat(name, value.ToObject<float>()); break;
            case Silk.NET.OpenGL.UniformType.FloatVec2:
                target.SetVector2(name, value.ToObject<Vector2>()); break;
            case Silk.NET.OpenGL.UniformType.FloatVec3:
                target.SetVector3(name, value.ToObject<Vector3>()); break;
            case Silk.NET.OpenGL.UniformType.FloatVec4:
                target.SetVector4(name, value.ToObject<Vector4>()); break;
        }
    }


    public void FillDefaults () {
        foreach (var kv in shader.Defaults) uniforms.TryAdd(kv.Key, kv.Value);
        //foreach (string key in Shader.ReservedGlobalUniforms) uniforms.Remove(key);
    }


    public Material Set (string name, object value) {
        if (!CheckUniform(name)) return this;
        uniforms[name] = value;
        Dirty = true;
        return this;
    }
    public Material SetInt (string name, int value) => Set(name, value);
    public Material SetFloat (string name, float value) => Set(name, value);
    public Material SetVector2 (string name, Vector2 value) => Set(name, value);
    public Material SetVector3 (string name, Vector3 value) => Set(name, value);
    public Material SetVector4 (string name, Vector4 value) => Set(name, value);
    public Material SetTexture (string name, Texture value) {
        textures[name] = value;
        if (name == Shader.uTexture) uniforms[Shader.uHasTexture] = 1;
        Dirty = true;
        return this;
    }

    public T Get<T> (string name, T fallback = default!) =>
        uniforms.TryGetValue(name, out object? v) && v is T t ? t : fallback;

    public bool Has (string name) => uniforms.ContainsKey(name);

    /// Newtonsoft reads object values back as long/double/JObject.
    /// Convert each one to the type the shader declares.
    void CoerceLoaded () {
        foreach (string key in uniforms.Keys.ToList()) {
            if (!shader.ActiveUniforms.TryGetValue(key, out UniformInfo info)) continue;
            object value = uniforms[key];
            uniforms[key] = info.Type switch {
                Silk.NET.OpenGL.UniformType.Int or Silk.NET.OpenGL.UniformType.Bool => Convert.ToInt32(value),
                Silk.NET.OpenGL.UniformType.Float => Convert.ToSingle(value),
                Silk.NET.OpenGL.UniformType.FloatVec2 => value is Vector2 v2 ? v2 : ((Newtonsoft.Json.Linq.JObject)value).ToObject<Vector2>(),
                Silk.NET.OpenGL.UniformType.FloatVec3 => value is Vector3 v3 ? v3 : ((Newtonsoft.Json.Linq.JObject)value).ToObject<Vector3>(),
                Silk.NET.OpenGL.UniformType.FloatVec4 => value is Vector4 v4 ? v4 : ((Newtonsoft.Json.Linq.JObject)value).ToObject<Vector4>(),
                _ => value,
            };
        }
    }

    private bool CheckUniform (string name) {
        if (shader.ActiveUniforms.ContainsKey(name)) return true;
        Log.log($"Material '{Name}': shader has no uniform '{name}'", LogType.warning);
        Log.log(new System.Diagnostics.StackTrace());
        return false;
    }

    public void Save (string path) {
        Prune(uniforms);
        Prune(textures);

        Path = path;
        Json.Write(Dirs.ResolveAssetWritePath(path), this);
    }
    public void Save () => Save(Path ?? $"Assets/Materials/{Name}.json");
    private void Prune<T> (Dictionary<string, T> dict) {
        foreach (string key in dict.Keys.ToList())
            if (!shader.ActiveUniforms.ContainsKey(key)) dict.Remove(key);
    }

    public static Material? Load (string path, int part = 100) {
        return Json.Read<Material>(path);
    }


    public void Dispose () { }

}
