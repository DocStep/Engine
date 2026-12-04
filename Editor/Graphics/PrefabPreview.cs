using Engine;
using Engine.Graphics;
using static Engine.Graphics.Shader;

namespace Editor.Graphics;


/// <summary>
/// Solo prefab preview: loads a prefab into memory without touching the active scene and
/// renders it as if it were the whole world — own post stack, own orbit camera, own render
/// item list. Used by the Prefab tab, similar to Unity's prefab stage.
/// </summary>
public static class PrefabPreview {

    private static PostProcessStack? stack;
    private static readonly OrbitCamera camera = new();
    private static readonly List<GameObject> roots = new();
    private static readonly List<RenderData> items = new();

    public static string? Path { get; private set; }
    public static bool HasContent => 0 < items.Count;
    public static uint Texture => stack?.OutputTexture ?? 0;
    /// <summary>Size of the last render, so the tab can show the image without stretching.</summary>
    public static Vector2 LastSize { get; private set; }

    private sealed class OrbitCamera : Camera {
        public Vector3 Target;
        public float Yaw = 2.6f;
        public float Pitch = 0.35f;
        public float Distance = 3f;

        private Vector3 Eye => Target + Distance*new Vector3(
            MathF.Cos(Pitch)*MathF.Sin(Yaw),
            MathF.Sin(Pitch),
            MathF.Cos(Pitch)*MathF.Cos(Yaw));

        public override Vector3 CameraPos => Eye;

        public override Matrix4x4 GetViewMatrix () => Matrix4x4.CreateLookAtLeftHanded(Eye, Target, Vector3.UnitY);

        public void Frame (Bounds bounds) {
            Target = (bounds.Min + bounds.Max)*0.5f;
            float radius = MathF.Max(0.01f, (bounds.Max - bounds.Min).Length()*0.5f);
            Distance = radius/MathF.Tan(FOV*Mathf.Deg2Rad*0.5f)*1.25f;
            Near = MathF.Max(0.01f, Distance*0.001f);
            Far = Distance*100f;
        }

        public void Rotate (float deltaX, float deltaY) {
            Yaw -= deltaX*0.01f;
            Pitch = Math.Clamp(Pitch + deltaY*0.01f, -MathF.PI*0.49f, MathF.PI*0.49f);
        }

        public void Zoom (float delta) => Distance = MathF.Max(0.05f, Distance*(1f - delta*0.1f));
    }

    /// <summary>Loads (or reloads) a prefab file for the solo view.</summary>
    public static void Load (string path) {
        path = System.IO.Path.GetFullPath(path);
        if (Path == path && HasContent) return;

        Unload();
        Path = path;

        try {
            roots.AddRange(Prefab.LoadObjects(path, registerInScene: false));
        } catch (Exception exception) {
            Log.log($"Could not preview prefab '{path}': {exception.Message}", LogType.error);
            Path = null;
            return;
        }

        BuildItems();
        camera.Frame(ComputeBounds());
    }

    public static void Unload () {
        foreach (GameObject root in roots) {
            if (root is { Destroyed: false }) root.DestroyImmediate();
        }
        roots.Clear();
        items.Clear();
        Path = null;
    }

    public static void Rotate (float deltaX, float deltaY) => camera.Rotate(deltaX, deltaY);
    public static void Zoom (float delta) => camera.Zoom(delta);

    /// <summary>Renders the preview into its own post stack. Called from RendererEditor.</summary>
    public static void Render (int width, int height) {
        if (Path is null || width < 1 || height < 1) return;

        if (items.Count == 0) BuildItems();
        if (items.Count == 0) return;

        /// Same chain as the game view: scene HDR → tonemap → FXAA (LDR).
        stack ??= new PostProcessStack {
            Tonemap = new PostProcessPass(AssetsEngine._mat_Tonemap) {
                OnApply = shader => {
                    shader.SetFloat(uExposure, 1f);
                    shader.SetInt(uTonemapMode, (int)TonemapMode.None);
                },
            },
        };
        if (stack.Effects.Count == 0)
            stack.Effects.Add(new PostProcessPass(AssetsEngine._mat_Fxaa) { Ldr = true, });

        /// Neutral ambient while the preview renders (main views already finished this frame),
        /// so the object reads clearly regardless of the scene's lighting setup.
        AmbientMode previousAmbient = Lighting.Ambient;
        Vector3 previousAmbientColor = Lighting.AmbientColor;
        float previousAmbientIntensity = Lighting.AmbientIntensity;
        Lighting.Ambient = AmbientMode.Color;
        Lighting.AmbientColor = new Vector3(0.42f, 0.44f, 0.48f);
        Lighting.AmbientIntensity = 1f;
        try {
            Renderer.Instance.RenderItemsView(stack, camera, items, width, height);
        } finally {
            Lighting.Ambient = previousAmbient;
            Lighting.AmbientColor = previousAmbientColor;
            Lighting.AmbientIntensity = previousAmbientIntensity;
        }
        LastSize = new Vector2(width, height);
    }

    /// <summary>Builds render items from the loaded hierarchy, mirroring MeshComponent.Update.</summary>
    private static void BuildItems () {
        items.Clear();
        foreach (GameObject root in roots) AddItems(root);
    }

    private static void AddItems (GameObject go) {
        if (go is null or { Destroyed: true }) return;

        MeshComponent? meshComponent = go.GetComponent<MeshComponent>();
        Mesh? mesh = meshComponent?.Mesh;
        if (mesh is not null && meshComponent!.Material is not null && mesh.Data is not null) {
            Matrix4x4 model = go.Transform.GetWorldMatrix();
            float distanceSquared = Vector3.DistanceSquared(go.Transform.Position, camera.CameraPos);
            Mesh lodMesh = LOD.GetLOD(mesh, distanceSquared);

            if (mesh.SubMeshes.Length <= 1) {
                items.Add(new RenderData {
                    model = model,
                    mesh = lodMesh,
                    material = meshComponent.Material,
                    primitiveType = mesh.Data.PrimitiveType,
                });
            } else {
                for (int i = 0; i < mesh.SubMeshes.Length; i++) {
                    Mesh.SubMesh sub = mesh.SubMeshes[i];
                    Material? overrideMaterial = null;
                    if (meshComponent.Materials is not null) {
                        foreach (Material? candidate in meshComponent.Materials) {
                            if (candidate?.Name == sub.MaterialName) {
                                overrideMaterial = candidate;
                                break;
                            }
                        }
                    }
                    Material mat = overrideMaterial
                        ?? (mesh.DefaultMaterials is not null && i < mesh.DefaultMaterials.Length
                            ? mesh.DefaultMaterials[i]
                            : meshComponent.Material);
                    items.Add(new RenderData {
                        model = model,
                        mesh = lodMesh,
                        material = mat,
                        primitiveType = mesh.Data.PrimitiveType,
                        indexOffset = sub.IndexOffset,
                        indexCount = sub.IndexCount,
                    });
                }
            }
        }

        foreach (Transform child in go.Transform.Children) AddItems(child.gameObject);
    }

    private static Bounds ComputeBounds () {
        Bounds bounds = Bounds.Empty;
        foreach (GameObject root in roots) AccumulateBounds(root, ref bounds);
        if (!bounds.IsValid) {
            bounds = new Bounds { Min = new Vector3(-0.5f), Max = new Vector3(0.5f) };
        }
        return bounds;
    }

    private static void AccumulateBounds (GameObject go, ref Bounds bounds) {
        if (go is null or { Destroyed: true }) return;

        MeshComponent? meshComponent = go.GetComponent<MeshComponent>();
        if (meshComponent?.Mesh?.Data is not null) {
            Matrix4x4 model = go.Transform.GetWorldMatrix();
            Vertex[] vertices = meshComponent.Mesh.Data.Vertices;
            for (int i = 0; i < vertices.Length; i++)
                bounds.Encapsulate(Vector3.Transform(vertices[i].Position, model));
        }

        foreach (Transform child in go.Transform.Children) AccumulateBounds(child.gameObject, ref bounds);
    }

    private struct Bounds {
        public Vector3 Min;
        public Vector3 Max;
        public bool IsValid;

        public static Bounds Empty => new() { Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue) };

        public void Encapsulate (Vector3 point) {
            Min = Vector3.Min(Min, point);
            Max = Vector3.Max(Max, point);
            IsValid = true;
        }
    }
}
