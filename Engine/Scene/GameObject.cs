using Engine.Graphics;
using Newtonsoft.Json;

namespace Engine;

public enum PrimitiveTypes {
    Cube,
    Sphere,
    Capsule,
    Plane,
    Cylinder,
    Cone,
    Torus,
    Suzanne,

    GizmoCube,
    GizmoSphere,
    GizmoCapsule,
    GizmoPlane,
}


public class GameObject : IDisposable, IAsset<GameObject> {
    public GameObject () {
        Id = Lib.Id;
        InitTransform();
        SceneManager.ActiveScene?.GameObjectAdd(this);
    }
    /// Used only by the deserializer — sets up runtime state without touching the scene.
    [JsonConstructor]
    internal GameObject (bool deserializing) {
        Id = Lib.Id;
        InitTransform();
        //SceneManager.ActiveScene.GameObjectAdd(this);
    }
    void InitTransform () {
        Transform tr = new Transform();
        TransformHandle = new TransformHandle(tr);
        SetTransform(tr);
    }
    public GameObject (PrimitiveTypes primitive, Vector3 position = new Vector3(), 
        Vector3 rotation = new Vector3(), Vector3 scale = default, string? name = default) {
        if (string.IsNullOrEmpty(name)) name = primitive.GetType().Name;
        if (scale.Equals(default)) scale = Vector3.One;

        Id = Lib.Id;
        Transform tr = new Transform();
        TransformHandle = new TransformHandle(tr);
        SetTransform(tr);
        Transform.Position = position;
        Transform.Rotation = Mathf.EulerToQuaternion(rotation);
        Transform.LocalScale = scale;
        
        MeshComponent mesh = AddComponent<MeshComponent>();
        switch (primitive) {
            case PrimitiveTypes.Cube:
                mesh.Mesh = AssetsEngine._mesh_Cube;
                //AddComponent<PhysicsComponent>();
                break;
            case PrimitiveTypes.Sphere:
                mesh.Mesh = AssetsEngine._mesh_Sphere;
                //AddComponent<PhysicsComponent>();
                break;
            case PrimitiveTypes.Capsule:
                mesh.Mesh = AssetsEngine._mesh_Capsule;
                //AddComponent<PhysicsComponent>();
                break;
            case PrimitiveTypes.Plane:
                mesh.Mesh = AssetsEngine._mesh_Plane;
                //AddComponent<PhysicsComponent>();
                break;
            case PrimitiveTypes.Cylinder:
                mesh.Mesh = AssetsEngine._mesh_Cylinder;
                break;
            case PrimitiveTypes.Cone:
                mesh.Mesh = AssetsEngine._mesh_Cone;
                break;
            case PrimitiveTypes.Torus:
                mesh.Mesh = AssetsEngine._mesh_Torus;
                break;
            case PrimitiveTypes.Suzanne:
                mesh.Mesh = AssetsEngine._mesh_Suzanne;
                break;

            /// <> <!>
            case PrimitiveTypes.GizmoCube:
                //MeshComponent colliderMesh = AddComponent<MeshComponent>();
                //colliderMesh.mesh = Gizmos._mesh_CubeWireframe;
                //colliderMesh.material = Gizmos._mat_GizmosGreen;
                break;
            case PrimitiveTypes.GizmoSphere:
                //colliderMesh = AddComponent<MeshComponent>();
                //colliderMesh.mesh = Gizmos._mesh_SphereWireframe;
                //colliderMesh.material = Gizmos._mat_GizmosGreen;
                break;
            case PrimitiveTypes.GizmoCapsule:
                //colliderMesh = AddComponent<MeshComponent>();
                //colliderMesh.mesh = Gizmos._mesh_CapsuleWireframe;
                //colliderMesh.material = Gizmos._mat_GizmosGreen;
                break;
            case PrimitiveTypes.GizmoPlane:
                //colliderMesh = AddComponent<MeshComponent>();
                //colliderMesh.mesh = Gizmos._mesh_PlaneWireframe;
                //colliderMesh.material = Gizmos._mat_GizmosGreen;
                break;
            default:
                break;
        }
        //mesh.material = AssetsEngine._mat_Lit;
        if (SceneManager.ActiveScene is null) return;
        SceneManager.ActiveScene?.GameObjectAdd(this);
    }

    [JsonIgnore] public readonly static string typeName = typeof(GameObject).Name;

    public string Name { get; set; } = TypeName;
    public long Id { get; set; }
    public string? Path { get; set; }

    private bool enabled = true;
    public bool Enabled {
        get => enabled;
        set {
            if (enabled == value) return;
            bool wasActive = IsActiveInHierarchy;
            enabled = value;
            NotifyHierarchyEnabledChanged(wasActive, IsActiveInHierarchy);
            Scene.MarkDirtyIfEditing();
        }
    }
    [JsonIgnore, Hide] public bool IsActiveInHierarchy => Enabled && (Transform.Parent?.gameObject.IsActiveInHierarchy ?? true);

    [JsonIgnore, Hide] private TransformHandle TransformHandle = null!;
    public Transform Transform => TransformHandle.Current;

    public readonly List<Component> Components = new List<Component>();
    //[JsonIgnore, Hide] private bool destroyed = false;

    [JsonIgnore] public const string TypeName = nameof(GameObject);


    public T? GetComponent<T> () where T : Component {
        if (Transform is T transform) return transform;

        foreach (Component component in Components) {
            if (component is T match) return match;
        }
        //throw new Exception($"Component of type {typeof(T)} not found in GameObject {Name}");
        return null;
    }
    public List<T> GetComponents<T> () where T : Component {
        List<T> result = new List<T>();
        GetComponents(result);
        return result;
    }
    /// Fills an existing list, so hot paths can reuse it and avoid allocations.
    public void GetComponents<T> (List<T> result) where T : Component {
        result.Clear();
        if (Transform is T transform) result.Add(transform);

        foreach (Component component in Components) {
            if (component is T match) result.Add(match);
        }
    }

    public T AddComponent<T> () where T : Component, new() => AddComponentInternal(new T());
    public T AddComponentInternal<T> (T component) where T : Component {
        if (component is Transform transform) {
            SetTransform(transform);
            return component;
        }

        Components.Add(component);
        component.gameObject = this;
        Scene.MarkDirtyIfEditing();
        ComponentsManager.Instance.ComponentRegister(component);
        return component;
    }
    public Component AddComponent (Type type) {
        if (type.IsAbstract || !typeof(Component).IsAssignableFrom(type))
            throw new ArgumentException($"{type.Name} is not a concrete Component");

        Component component = (Component)Activator.CreateInstance(type)!;
        return AddComponentInternal(component);
    }

    /// Used only by the deserializer — attaches the component to this GameObject
    /// (list + SetParent) without registering it, so no lifecycle callback fires
    /// until fields are fully populated. Caller must follow up with RegisterComponentsInternal.
    internal T AttachComponentInternal<T> (T component) where T : Component {
        if (component is Transform transform) {
            SetTransform(transform);
            return component;
        }

        Components.Add(component);
        component.gameObject = this;
        return component;
    }

    public void RemoveComponent<T> () where T : Component {
        foreach (Component comp in Components) {
            if (comp is T match) {
                RemoveComponent(match);
                return;
            }
        }
    }
    public void RemoveComponent (Component component) {
        if (component is Transform) return;
        if (!Components.Remove(component)) return;

        Scene.MarkDirtyIfEditing();
        ComponentsManager.Instance.ComponentUnregister(component); /// OnRemove runs here, gameObject still valid
        component.gameObject = null!;
    }

    /// Used only by the deserializer, after all fields on this GameObject's components
    /// have been read — brings every attached component live.
    internal void RegisterComponentsInternal () {
        foreach (Component component in Components) 
            ComponentsManager.Instance.ComponentRegister(component);
    }


    internal void SetTransform (Transform transform) {
        Transform? previous = TransformHandle.Current;
        transform.gameObject = this;

        if (previous is not null)
            transform.CopyFrom(previous);

        TransformHandle.Rebind(transform);
    }

    internal void NotifyHierarchyEnabledChanged (bool wasActive, bool isActive) {
        Transform.NotifyEnabledChanged(wasActive, isActive);
        foreach (Component component in Components)
            component.NotifyEnabledChanged(wasActive, isActive);

        foreach (Transform child in Transform.Children) {
            GameObject childObject = child.gameObject;
            childObject.NotifyHierarchyEnabledChanged(wasActive && childObject.Enabled, isActive && childObject.Enabled);
        }
    }

    [JsonIgnore, Hide] public bool Destroyed = false;
    [JsonIgnore, Hide] private bool destroyedImmediate = false;
    [JsonIgnore, Hide] private static readonly System.Collections.Concurrent.ConcurrentQueue<GameObject> DestroyQueue =
        new System.Collections.Concurrent.ConcurrentQueue<GameObject>();

    /// <summary>Safe to call from any thread.</summary>
    private static void EnqueueDestroy (GameObject go) {
        DestroyQueue.Enqueue(go);
    }

    public void Destroy () {
        if (Destroyed) return;
        Destroyed = true;
        EnqueueDestroy(this);
    }
    public void DestroyImmediate () {
        /// Guarded so a child that was also queued (or reached again through
        /// SceneManager.UnloadAll) is not torn down twice.
        if (destroyedImmediate) return;
        destroyedImmediate = true;
        Destroyed = true;

        /// Destroying an object destroys its subtree. Detaching only the object would leave
        /// children parented to a dead transform: invisible in the hierarchy, still rendered,
        /// and silently dropped by Scene.Save (it writes roots only).
        Transform[] children = Transform.Children.ToArray();
        for (int c = 0; c < children.Length; c++)
            children[c].gameObject?.DestroyImmediate();

        Transform.Parent = null;

        int count = Components.Count;
        for (int i = count - 1; i >= 0; i--) {
            ComponentsManager.Instance.ComponentUnregister(Components[i]);
        }
        Components.Clear();

        ComponentsManager.Instance.ComponentUnregister(Transform);
        if (SceneManager.ActiveScene is null) return;
        SceneManager.ActiveScene.GameObjects.Remove(this);
        Scene.MarkDirtyIfEditing();

        Dispose();
    }

    /// <summary>Main thread only. Call once per frame before Update().</summary>
    public static void Flush () {
        //Log.log();
        while (DestroyQueue.TryDequeue(out GameObject? go)) {
            go.DestroyImmediate();
        }
    }




    public void Save (string path) {
        Prefab.Save(this, path);
    }

    public static GameObject Load (string path, int part = 100) {
        return Prefab.Load(path);
    }



    public void Dispose () {

    }

}
