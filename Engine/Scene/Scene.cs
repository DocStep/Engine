using Newtonsoft.Json;

using System.Linq;

namespace Engine;


public class Scene : IAsset<Scene> {
    public Scene () {
        Name = GetType().Name;
        SceneManager.Instance.Scenes.Add(this);
        OnGenerate();
    }
    [JsonConstructor]
    internal Scene (bool deserializing) {
        //Name = GetType().Name;
        //SceneManager.Instance.scenes.Add(this);
    }

    /*public Scene (string path) {
        Name = GetType().Name;
        SceneManager.Instance.scenes.Add(this);
        Load();
    }*/

    [JsonIgnore] public readonly static string TypeName = typeof(Scene).Name;
    [JsonIgnore] public bool Enabled { get; set; } = true;
    [JsonIgnore] public bool IsDirty { get; private set; }

    public string Name { get; set; } = nameof(Scene);
    public long Id { get; set; }
    public string? Path { get; set; }

    [JsonProperty] protected readonly List<GameObject> Objects = new List<GameObject>();
    public List<GameObject> GameObjects => Objects;



    public void GameObjectAdd (GameObject gameObject) {
        if (Objects.Contains(gameObject)) return;
        Objects.Add(gameObject);
        MarkDirtyIfEditing();
    }
    /// <summary>Reorders an existing object; root order in this list is the hierarchy order.</summary>
    public void MoveGameObject (GameObject gameObject, int index) {
        if (!Objects.Remove(gameObject)) return;

        Objects.Insert(Math.Clamp(index, 0, Objects.Count), gameObject);
        MarkDirtyIfEditing();
    }
    public void MarkDirty () => IsDirty = true;
    public void MarkSaved () {
        IsDirty = false;
        _savedSnapshot = SerializeContent();
    }

    /// <summary>Serialized scene as it was last loaded or saved; null before the first snapshot.</summary>
    [JsonIgnore] private string? _savedSnapshot;

    /// <summary>
    /// True only when the scene would be written differently than it was last loaded or saved.
    /// The raw dirty flag is optimistic: engine bookkeeping (component registration, streaming,
    /// editor syncs) can set it without a serialized value changing, which used to pop the save
    /// prompt on a plain scene switch. Comparing the serialized content keeps that prompt
    /// meaningful — and, unlike comparing the file's hash with itself, it also notices real
    /// in-memory edits, which no disk write had ever reflected.
    /// </summary>
    [JsonIgnore]
    public bool HasUnsavedChanges {
        get {
            if (!IsDirty) return false;
            return _savedSnapshot is null || !string.Equals(SerializeContent(), _savedSnapshot, StringComparison.Ordinal);
        }
    }

    /// <summary>Exactly what <see cref="Save"/> would write for the current objects.</summary>
    private string SerializeContent () {
        List<GameObject> roots = Objects.Where(go => go.Transform.Parent is null).ToList();
        return Prefab.SerializeObjects(roots);
    }
    internal static void MarkDirtyIfEditing () {
        if (ArgsUtils.isEditor && Engine.Instance.EngineState == EngineStates.Paused)
            SceneManager.ActiveScene?.MarkDirty();
    }
    /*public void ObjectRemove (GameObject gameObject) {
        objects.Remove(gameObject);
    }*/


    public virtual void OnGenerate () {

    }



    public GameObject? Find (string name) {
        for (int i = 0; i < Objects.Count; i++) {
            if (Objects[i].Name == name)
                return Objects[i];
        }
        return null;
    }



    public virtual void DrawRaw () {

    }


    public JObj ToJObj () {
        PreSave();
        return new JObj(TypeName, this);
    }

    public void PreSave () {
        /// Own
        /// ...

        /*int count = GameObjects.Count;
        for (int i = 0; i < count; i++) {
            GameObjects[i].PreSave();
        }*/
    }
    public void PostLoad () {
        
    }


    public void Save (string path) {
        // Only top-level scene objects are file roots; children remain part of
        // their parent's flattened hierarchy. Prefab.Save accepts a selected
        // child explicitly and intentionally treats that child as a root.
        List<GameObject> roots = Objects.Where(go => go.Transform.Parent is null).ToList();
        if (!IsDirty) {
            // Compact chunk layers own their sidecar data, so flush them even
            // when no ordinary scene field is dirty.
            Prefab.PrepareChunkData(roots);
            return;
        }
        Prefab.SaveObjects(roots, path);
        Path = System.IO.Path.GetFullPath(path);
        MarkSaved();

        Log.log($"Scene saved: {Name}");
    }
    public static Scene Create (string path) {
        string fullPath = System.IO.Path.GetFullPath(path);
        string? directory = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        Scene scene = new Scene(true) {
            Path = fullPath,
            Name = System.IO.Path.GetFileNameWithoutExtension(fullPath),
        };
        scene.MarkDirty();
        scene.Save(fullPath);
        return scene;
    }

    public static Scene? Load (string path, int part = 100) {
        if (!System.IO.Path.HasExtension(path) && File.Exists(path + ".json")) path += ".json";
        if (!File.Exists(path)) return null;

        /// The new scene has to be the active one before objects are read, because
        /// Prefab registers each GameObject with SceneManager.ActiveScene. It is inserted
        /// ahead of the current scene(s) so a failed read can be discarded without leaving
        /// a half-loaded scene active (which could then be saved over the source file).
        Scene scene = new Scene(true) {
            Path = path,
            Name = System.IO.Path.GetFileNameWithoutExtension(path),
        };
        SceneManager.Instance.Scenes.Insert(0, scene);
        try {
            Prefab.LoadObjects(path);
        } catch (Exception exception) {
            /// Reflection-based object creation wraps the real failure; keep it visible.
            Exception root = exception is System.Reflection.TargetInvocationException { InnerException: { } inner }
                ? inner
                : exception;
            Log.log($"Failed to load scene '{path}': {root.Message}\n{root.StackTrace}", LogType.error);
            DestroyObjects(scene);
            SceneManager.Instance.Scenes.Remove(scene);
            return null;
        }

        /// Only a fully-read scene may replace the previous one(s). Detach it first so the
        /// teardown of the old objects cannot mark the freshly loaded scene dirty.
        SceneManager.Instance.Scenes.Remove(scene);
        List<Scene> previous = new List<Scene>(SceneManager.Instance.Scenes);
        foreach (Scene loaded in previous) DestroyObjects(loaded);
        SceneManager.Instance.Scenes.Clear();
        SceneManager.Instance.Scenes.Add(scene);
        scene.MarkSaved();
        SceneManager.de_SceneChanged?.Invoke();
        return scene;
    }
    private static void DestroyObjects (Scene scene) {
        List<GameObject> objects = new List<GameObject>(scene.GameObjects);
        for (int i = objects.Count - 1; 0 <= i; i--)
            if (!objects[i].Destroyed) objects[i].DestroyImmediate();
    }


    public void Dispose () {

    }
}
