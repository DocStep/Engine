using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Engine;


public static class Prefab {

    private static readonly BindingFlags FieldFlags = BindingFlags.Public | BindingFlags.Instance;
    private static readonly MethodInfo AssetsLoadMethod = typeof(Assets).GetMethod(nameof(Assets.Load))!;
    private static readonly Dictionary<Type, MethodInfo?> OnLoadedCache = new();

    private static readonly Dictionary<string, Type> TypesByName = AppDomain.CurrentDomain.GetAssemblies()
        .SelectMany(a => a.GetTypes())
        .Where(t => !t.IsAbstract && !t.IsInterface)
        .GroupBy(t => t.Name)
        .ToDictionary(g => g.Key, g => g.First());

    private sealed class ShortNameBinder : Newtonsoft.Json.Serialization.ISerializationBinder {
        public Type BindToType (string? assemblyName, string typeName) => TypesByName[typeName];
        public void BindToName (Type serializedType, out string? assemblyName, out string? typeName) {
            assemblyName = null;
            typeName = serializedType.Name;
        }
    }

    private static readonly JsonSerializer PolymorphicSerializer = new JsonSerializer {
        TypeNameHandling = TypeNameHandling.Auto,
        SerializationBinder = new ShortNameBinder(),
    };



    public static void Save (GameObject go, string path) {
        go.Path = path;
        SaveObjects(new List<GameObject> { go }, path);
    }

    public static GameObject Load (string path, int part = 100) {
        return LoadObjects(path)[0];
    }




    /// Serializes any set of GameObject trees (roots + all descendants) to one file.
    /// Used directly by Scene; Prefab.Save wraps it with a single root.
    public static void SaveObjects (List<GameObject> roots, string path) {
        path = Dirs.ResolveAssetWritePath(path);
        PrepareChunkData(roots);
        File.WriteAllText(path, SerializeObjects(roots));
    }

    /// <summary>
    /// The exact JSON a save would write, without touching the file. The scene uses it to tell
    /// real edits from bookkeeping-only dirty flags: engine internals mark the scene dirty
    /// freely, so "unsaved changes" means the serialized content changed, not the flag.
    /// Chunk data is not prepared here — flushing sidecar packs is a save-time side effect.
    /// </summary>
    public static string SerializeObjects (List<GameObject> roots) {
        PrefabContext ctx = new PrefabContext();
        List<GameObject> flat = new List<GameObject>();
        HashSet<GameObject> seen = new HashSet<GameObject>();
        HashSet<GameObject> runtimeChunks = FindRuntimeChunkObjects(roots);
        foreach (GameObject root in roots) Flatten(root, flat, seen, runtimeChunks);
        AssignWriteIds(flat, ctx);

        JObject json = new JObject {
            // Explicit roots matter for prefab creation from a selected child: the
            // selected object is the prefab root even while it remains parented in
            // the source scene.
            ["Roots"] = new JArray(roots.Where(ctx.WriteIds.ContainsKey).Select(g => ctx.WriteIds[g])),
            ["Objects"] = WriteObjects(flat, ctx),
        };
        return json.ToString(Formatting.Indented);
    }

    /// Mirror of SaveObjects — returns every root GameObject, in file order.
    public static List<GameObject> LoadObjects (string path) => LoadObjects(path, registerInScene: true);

    /// <summary>
    /// Loads a prefab without touching the active scene when <paramref name="registerInScene"/>
    /// is false: the objects are instantiated and fully deserialized, but neither added to a
    /// scene nor registered with the component manager. Used by the editor prefab preview.
    /// </summary>
    public static List<GameObject> LoadObjects (string path, bool registerInScene) {
        if (!Path.HasExtension(path) && File.Exists(path + ".json")) path += ".json";
        JObject json = JObject.Parse(File.ReadAllText(path));
        PrefabContext ctx = new PrefabContext();
        ReadObjects((JArray)json["Objects"]!, ctx, registerInScene);
        return json["Roots"]!.Select(r => (GameObject)ctx.ReadObjects[r.Value<int>()]).ToList();
    }


    private static HashSet<GameObject> FindRuntimeChunkObjects (List<GameObject> roots) {
        HashSet<GameObject> runtimeChunks = new HashSet<GameObject>();
        HashSet<GameObject> visited = new HashSet<GameObject>();
        Stack<GameObject> pending = new Stack<GameObject>(roots);

        while (pending.Count > 0) {
            GameObject gameObject = pending.Pop();
            if (!visited.Add(gameObject)) continue;

            foreach (ChunksGrid grid in gameObject.Components.OfType<ChunksGrid>()) {
                foreach (ChunkLayer layer in grid.Layers)
                    if (!grid.SaveChunks || layer.UsesCompactDataPack)
                        foreach (List<GameObject> chunkObjects in layer.GameObjects.Values)
                            runtimeChunks.UnionWith(chunkObjects);
            }

            foreach (Transform child in gameObject.Transform.Children)
                pending.Push(child.gameObject);
        }

        return runtimeChunks;
    }

    internal static void PrepareChunkData (List<GameObject> roots) {
        HashSet<GameObject> visited = new HashSet<GameObject>();
        Stack<GameObject> pending = new Stack<GameObject>(roots);
        while (pending.Count > 0) {
            GameObject gameObject = pending.Pop();
            if (!visited.Add(gameObject)) continue;
            foreach (ChunksGrid grid in gameObject.Components.OfType<ChunksGrid>())
                grid.PrepareSave();
            foreach (Transform child in gameObject.Transform.Children)
                pending.Push(child.gameObject);
        }
    }

    private static void Flatten (GameObject go, List<GameObject> into, HashSet<GameObject> seen, HashSet<GameObject> runtimeChunks) {
        if (!seen.Add(go) || runtimeChunks.Contains(go)) return;
        into.Add(go);
        foreach (Transform child in go.Transform.Children) Flatten(child.gameObject, into, seen, runtimeChunks);
    }

    private static void AssignWriteIds (List<GameObject> flat, PrefabContext ctx) {
        int nextId = 0;
        foreach (GameObject g in flat) {
            ctx.WriteIds[g] = nextId++;
            ctx.WriteIds[g.Transform] = nextId++;
            foreach (Component c in g.Components) {
                ctx.WriteIds[c] = nextId++;

                foreach (FieldInfo field in c.GetType().GetFields(FieldFlags)) {
                    if (field.IsDefined(typeof(JsonIgnoreAttribute))) continue;
                    object? value = field.GetValue(c);
                    if (value is IAsset asset && asset.Path == null && !ctx.WriteIds.ContainsKey(asset)) {
                        ctx.WriteIds[asset] = nextId++;
                        ctx.InlineAssets.Add(asset);
                    }
                }
            }
        }
    }

    private static JArray WriteObjects (List<GameObject> flat, PrefabContext ctx) {
        JArray objects = new JArray();
        foreach (GameObject go in flat) {
            //Log.log("GameObject", go.Name);
            objects.Add(WriteGameObjectEntry(go, ctx));
            objects.Add(WriteTransformEntry(go.Transform, ctx));
            foreach (Component comp in go.Components) {
                //Log.log("Component", comp.Name);
                objects.Add(WriteComponentEntry(comp, ctx));
            }
        }
        foreach (IAsset asset in ctx.InlineAssets) {
            //Log.log("IAsset", asset.Name);
            objects.Add(WriteAssetEntry(asset, ctx));
        }
        return objects;
    }

    /// Same shape as WriteComponentEntry, minus the "GameObject" back-ref — inline assets aren't
    /// owned by a GameObject.
    private static JObject WriteAssetEntry (IAsset asset, PrefabContext ctx) {
        JObject obj = new JObject {
            ["$id"] = ctx.WriteIds[asset],
            ["Type"] = asset.GetType().Name,
        };
        foreach (FieldInfo field in asset.GetType().GetFields(FieldFlags)) {
            if (field.IsDefined(typeof(JsonIgnoreAttribute))) continue;
            obj[field.Name] = WriteValue(field.GetValue(asset), ctx);
        }
        return obj;
    }

    /// Two-pass load: instantiate every GameObject/Component up front (fields still default)
    /// so every $ref in pass 2 resolves regardless of file order, then fill in fields.
    /// A final pass registers GameObjects with the scene and components with ComponentsManager
    /// only once the whole hierarchy (Transform.Parent) and all fields are fully resolved —
    /// so nothing with a lifecycle callback (e.g. ChunksGrid generating its cells) ever runs
    /// against default/unparented state.
    private static void ReadObjects (JArray objects, PrefabContext ctx, bool registerInScene = true) {
        Dictionary<int, JObject> byId = objects.Cast<JObject>().ToDictionary(o => o["$id"]!.Value<int>());

        foreach (JObject entry in objects.Cast<JObject>()) {
            if (entry["Type"]!.Value<string>() != "GameObject") continue;

            GameObject go = new GameObject(true) { Name = entry["Name"]!.Value<string>()! };
            ctx.ReadObjects[entry["$id"]!.Value<int>()] = go;
            ctx.ReadObjects[entry["Transform"]!["$ref"]!.Value<int>()] = go.Transform;

            foreach (JToken componentRef in entry["Components"]!) {
                int componentId = componentRef.Value<int>();
                JObject componentEntry = byId[componentId];
                Type type = ComponentTypes.Resolve(componentEntry["Type"]!.Value<string>()!);
                Component component = (Component)Activator.CreateInstance(type)!;
                go.AttachComponentInternal(component); // attach only — no register yet
                ctx.ReadObjects[componentId] = component;
            }
        }

        /// Pass 1b: any entry not already claimed by a GameObject or its Components list is a
        /// standalone inline asset (Path == null at save time) — instantiate it directly.
        foreach (JObject entry in objects.Cast<JObject>()) {
            string type = entry["Type"]!.Value<string>()!;
            if (type == "GameObject" || type == "Transform") continue;
            int id = entry["$id"]!.Value<int>();
            if (ctx.ReadObjects.ContainsKey(id)) continue; // already a Component

            ctx.ReadObjects[id] = Activator.CreateInstance(TypesByName[type])!;
        }

        foreach (JObject entry in objects.Cast<JObject>()) {
            string type = entry["Type"]!.Value<string>()!;
            if (type == "GameObject") continue;

            if (type == "Transform") {
                Transform tr = (Transform)ctx.ReadObjects[entry["$id"]!.Value<int>()];
                JToken parentRef = entry["Parent"]!;
                if (parentRef.Type != JTokenType.Null) tr.Parent = (Transform)ctx.ReadObjects[parentRef["$ref"]!.Value<int>()];
                tr.LocalPosition = entry["LocalPosition"]!.ToObject<Vector3>();
                tr.LocalEuler = entry["LocalEuler"]!.ToObject<Vector3>();
                tr.LocalScale = entry["LocalScale"]!.ToObject<Vector3>();
                continue;
            }

            object obj = ctx.ReadObjects[entry["$id"]!.Value<int>()]; /// Component or inline IAsset — same field-fill either way
            ReadFields(obj, entry, ctx);

            if (obj is IOnLoaded onLoad) onLoad.OnLoaded();
            //MethodInfo? onLoaded = obj.GetType()
            //    .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            //    .FirstOrDefault(m => m.IsDefined(typeof(OnLoaded)) && m.GetParameters().Length == 0);
            //onLoaded?.Invoke(obj, null);
        }

        /// Pass 3: hierarchy and fields are fully resolved now — safe to register with the
        /// scene and bring components live. Previews skip this so their objects never join
        /// the active scene or the update loops.
        if (!registerInScene) return;

        foreach (JObject entry in objects.Cast<JObject>()) {
            if (entry["Type"]!.Value<string>() != "GameObject") continue;
            GameObject go = (GameObject)ctx.ReadObjects[entry["$id"]!.Value<int>()];
            SceneManager.ActiveScene?.GameObjectAdd(go);
            go.RegisterComponentsInternal();
        }
    }

    //private static MethodInfo? GetOnLoaded (Type type) {
    //    if (OnLoadedCache.TryGetValue(type, out MethodInfo? cached)) return cached;
    //    MethodInfo? method = type
    //        .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
    //        .FirstOrDefault(m => m.IsDefined(typeof(OnLoaded)) && m.GetParameters().Length == 0);
    //    OnLoadedCache[type] = method;
    //    return method;
    //}


    private static JObject WriteGameObjectEntry (GameObject go, PrefabContext ctx) {
        return new JObject {
            ["$id"] = ctx.WriteIds[go],
            ["Type"] = "GameObject",
            ["Name"] = go.Name,
            ["Transform"] = new JObject { ["$ref"] = ctx.WriteIds[go.Transform] },
            ["Components"] = new JArray(go.Components.Select(c => ctx.WriteIds[c])),
        };
    }

    private static JObject WriteTransformEntry (Transform tr, PrefabContext ctx) {
        return new JObject {
            ["$id"] = ctx.WriteIds[tr],
            ["Type"] = "Transform",
            ["GameObject"] = new JObject { ["$ref"] = ctx.WriteIds[tr.gameObject] },
            ["LocalPosition"] = JToken.FromObject(tr.LocalPosition),
            ["LocalEuler"] = JToken.FromObject(tr.LocalEuler),
            ["LocalScale"] = JToken.FromObject(tr.LocalScale),
            ["Parent"] = tr.Parent != null && ctx.WriteIds.TryGetValue(tr.Parent, out int pid)
                ? new JObject { ["$ref"] = pid }
                : JValue.CreateNull(),
        };
    }

    private static JObject WriteComponentEntry (Component c, PrefabContext ctx) {
        JObject obj = new JObject {
            ["$id"] = ctx.WriteIds[c],
            ["Type"] = c.GetType().Name,
            ["GameObject"] = new JObject { ["$ref"] = ctx.WriteIds[c.gameObject] },
        };
        foreach (FieldInfo field in c.GetType().GetFields(FieldFlags)) {
            if (field.IsDefined(typeof(JsonIgnoreAttribute))) continue;
            obj[field.Name] = WriteValue(field.GetValue(c), ctx);
        }
        foreach (PropertyInfo property in c.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
            JsonPropertyAttribute? jsonProperty = property.GetCustomAttribute<JsonPropertyAttribute>();
            if (jsonProperty is null || !property.CanRead || property.GetIndexParameters().Length != 0
                || property.IsDefined(typeof(JsonIgnoreAttribute))) continue;
            obj[jsonProperty.PropertyName ?? property.Name] = WriteValue(property.GetValue(c), ctx);
        }
        return obj;
    }

    private static JToken WriteValue (object? value, PrefabContext ctx) {
        if (value is null) return JValue.CreateNull();
        if (value is Transform transform) return ctx.WriteIds.TryGetValue(transform, out int id) ? new JObject { ["$ref"] = id } : JValue.CreateNull();
        if (value is GameObject refGo) return ctx.WriteIds.TryGetValue(refGo, out int id) ? new JObject { ["$ref"] = id } : JValue.CreateNull();
        if (value is IAsset asset) {
            if (asset.Path != null) return JToken.FromObject(asset.Path);
            return ctx.WriteIds.TryGetValue(asset, out int id) ? new JObject { ["$ref"] = id } : JValue.CreateNull();
        }
        return JToken.FromObject(value, PolymorphicSerializer);
    }

    private static void ReadFields (object c, JObject obj, PrefabContext ctx) {
        foreach (FieldInfo field in c.GetType().GetFields(FieldFlags)) {
            if (field.IsDefined(typeof(JsonIgnoreAttribute))) continue;
            if (!obj.TryGetValue(field.Name, out JToken? token) || token == null) continue;
            field.SetValue(c, ReadValue(field.FieldType, token, ctx));
        }
        foreach (PropertyInfo property in c.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
            JsonPropertyAttribute? jsonProperty = property.GetCustomAttribute<JsonPropertyAttribute>();
            if (jsonProperty is null || !property.CanWrite || property.GetIndexParameters().Length != 0
                || property.IsDefined(typeof(JsonIgnoreAttribute))) continue;
            string propertyName = jsonProperty.PropertyName ?? property.Name;
            if (!obj.TryGetValue(propertyName, out JToken? token) || token == null) continue;
            property.SetValue(c, ReadValue(property.PropertyType, token, ctx));
        }
    }

    private static object? ReadValue (Type fieldType, JToken token, PrefabContext ctx) {
        if (token.Type == JTokenType.Null) return null;
        if (fieldType.IsArray && token is JArray array) {
            Type elementType = fieldType.GetElementType()!;
            Array result = Array.CreateInstance(elementType, array.Count);
            for (int i = 0; i < array.Count; i++)
                result.SetValue(ReadValue(elementType, array[i], ctx), i);
            return result;
        }
        if (typeof(Transform).IsAssignableFrom(fieldType))
            return ctx.ReadObjects.TryGetValue(token["$ref"]!.Value<int>(), out object? o) ? (Transform)o : null;
        if (typeof(GameObject).IsAssignableFrom(fieldType))
            return ctx.ReadObjects.TryGetValue(token["$ref"]!.Value<int>(), out object? o) ? (GameObject)o : null;
        if (typeof(IAsset).IsAssignableFrom(fieldType)) {
            if (token.Type == JTokenType.Object) {
                if (token["$ref"]?.Value<int>() is int refId && ctx.ReadObjects.TryGetValue(refId, out object? referenced))
                    return referenced;
                string? assetPath = token["Path"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(assetPath))
                    return AssetsLoadMethod.MakeGenericMethod(fieldType).Invoke(null, [assetPath]);

                object inlineAsset = Activator.CreateInstance(fieldType)!;
                JObject assetObject = (JObject)token;
                ReadFields(inlineAsset, assetObject, ctx);
                foreach (PropertyInfo property in fieldType.GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
                    if (!property.CanWrite || property.GetIndexParameters().Length != 0
                        || property.IsDefined(typeof(JsonIgnoreAttribute))) continue;
                    if (assetObject.TryGetValue(property.Name, out JToken? propertyToken))
                        property.SetValue(inlineAsset, ReadValue(property.PropertyType, propertyToken, ctx));
                }
                if (inlineAsset is IOnLoaded onLoaded) onLoaded.OnLoaded();
                return inlineAsset;
            }
            return AssetsLoadMethod.MakeGenericMethod(fieldType).Invoke(null, [token.Value<string>()!]);
        }
        return token.ToObject(fieldType, PolymorphicSerializer);
    }




}
