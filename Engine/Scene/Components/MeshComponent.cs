using Newtonsoft.Json;

namespace Engine.Graphics;


public class MeshComponent : Component, IUpdateAtFreeze {

    [Hide, JsonIgnore] private Mesh? mesh;
    [JsonProperty("Mesh")]
    public Mesh? Mesh {
        get => mesh;
        set {
            if (ReferenceEquals(mesh, value)) return;
            mesh = value;
            if (_gameObject is not null)
                _gameObject.GetComponent<global::Engine.MeshColliderComponent>()?.SetMesh(value);
        }
    }
    public Material? Material = AssetsEngine._mat_Lit;
    public Material[]? Materials;

    /// <summary>
    /// Per-object normal shading. <see cref="ShadingMode.Model"/> (default) renders the normals
    /// authored in the file — Blender's sharp edges and smooth regions come through untouched.
    /// Smooth averages every face into a fully smooth surface; Flat derives per-face normals in
    /// the shader from the triangle plane.
    /// </summary>
    [InspectorName("Shading")]
    public ShadingMode Shading = ShadingMode.Model;


    public void Update () {
        if (Renderer.Instance.Camera is null || Mesh is null || Material is null) return;

        Matrix4x4 model = gameObject.Transform.GetWorldMatrix();
        Silk.NET.OpenGL.PrimitiveType primitiveType = Mesh.Data is not null ? Mesh.Data.PrimitiveType : default;
        byte shading = (byte)Shading;

        Mesh shadedMesh = LOD.GetLOD(Mesh, Vector3.DistanceSquared(gameObject.Transform.Position, Renderer.Instance.Camera.CameraPos));
        if (Shading == ShadingMode.Smooth) shadedMesh = shadedMesh.SmoothVariant;

        if (Mesh.SubMeshes.Length <= 1) {
            RenderData renderData = new RenderData() {
                model = model,
                mesh = shadedMesh,
                material = Material,
                primitiveType = primitiveType,
                shading = shading,
            };
            Renderer.Instance.AddRenderData(renderData);
            return;
        }

        for (int i = 0; i < Mesh.SubMeshes.Length; i++) {
            Mesh.SubMesh sub = Mesh.SubMeshes[i];
            Material mat = ResolveSubMeshMaterial(i, sub) ?? Material;

            RenderData renderData = new RenderData() {
                model = model,
                mesh = shadedMesh,
                material = mat,
                primitiveType = primitiveType,
                indexOffset = sub.IndexOffset,
                indexCount = sub.IndexCount,
                shading = shading,
            };
            Renderer.Instance.AddRenderData(renderData);
        }
    }

    /// <summary>
    /// The entry in <see cref="Materials"/> that overrides one submesh — by index when the
    /// array covers every submesh (what the inspector writes when a material is dragged onto a
    /// submesh row), otherwise by material name — old scenes assigned just the group they
    /// wanted to override, and FBX/OBJ submesh ordering is not guaranteed, so the name is the
    /// only stable key. Null when the scene assigns nothing to this group, whether or not the
    /// array is long enough: index entries can be null, and the name match still applies then.
    /// </summary>
    public Material? ResolveSubMeshOverride (int index, Mesh.SubMesh sub) {
        if (Materials is null) return null;

        if (Mesh is not null && Materials.Length == Mesh.SubMeshes.Length && index < Materials.Length
            && Materials[index] is { } byIndex)
            return byIndex;

        foreach (Material? candidate in Materials) {
            if (candidate?.Name == sub.MaterialName) return candidate;
        }
        return null;
    }

    /// <summary>
    /// The material one submesh renders with: its <see cref="Materials"/> override, then the
    /// model's own .mtl material, then the object-wide <see cref="Material"/> fallback. The
    /// inspector draws this exact resolution, so its rows never disagree with what renders.
    /// </summary>
    public Material? ResolveSubMeshMaterial (int index, Mesh.SubMesh sub) =>
        ResolveSubMeshOverride(index, sub)
        ?? (Mesh?.DefaultMaterials is { } defaults && index < defaults.Length
            ? defaults[index]
            : null)
        ?? Material;

}
