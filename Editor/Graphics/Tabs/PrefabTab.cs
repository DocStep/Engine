using System.Linq;
using ImGuiNET;
using Newtonsoft.Json.Linq;

namespace Editor.Graphics;


/// <summary>
/// Read-only inspector for prefab (and scene) files. Parses the flat serialization format
/// directly — "Roots" + "Objects" with $id/$ref links — so it can show a file without
/// instantiating it into the running scene.
/// </summary>
public class PrefabTab : IEditorTab {

    private static PrefabTab? _instance;
    private static bool _wantsRender;

    /// <summary>Pixel size the solo prefab view should render at; consumed by RendererEditor next frame.</summary>
    public static Vector2 PreviewRenderSize { get; private set; }

    public PrefabTab () {
        _instance = this;
    }

    public string Name { get; set; } = "Prefab";
    /// <summary>Hidden until a prefab is opened from the Explorer (or toggled in the Tabs menu).</summary>
    public bool isActive { get; set; }

    /// <summary>True while the tab is visible, so RendererEditor renders the solo prefab view.</summary>
    public static bool WantsPreview => _instance is not null && _instance.isActive && _wantsRender && _path is not null;

    private static string? _path;
    private static bool _reloadRequested;
    private static bool _loaded;
    private static string? _error;

    private static Dictionary<int, JObject> _byId = new();
    /// <summary>GameObject ids straight from the file's Roots array.</summary>
    private static readonly List<int> _roots = new();
    /// <summary>Transform id → child GameObject ids.</summary>
    private static readonly Dictionary<int, List<int>> _children = new();
    /// <summary>Transform id → owning GameObject id.</summary>
    private static readonly Dictionary<int, int> _owner = new();

    public static string? CurrentPath => _path;

    /// <summary>Opens a prefab or scene file in the viewer, with a solo 3D preview.</summary>
    public static void OpenPreview (string path) {
        _path = Path.GetFullPath(path);
        _reloadRequested = true;
        PrefabPreview.Load(_path);
        EditorTabs.Open("Prefab");
    }

    public void Draw () {
        bool visible = ImGui.Begin(Name, EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        _wantsRender = visible;
        if (!visible) {
            ImGui.End();
            return;
        }

        if (_path is null) {
            ImGui.TextDisabled("No prefab open — double-click a prefab in the Explorer.");
            ImGui.End();
            return;
        }

        EnsureLoaded();

        ImGui.TextUnformatted(Path.GetFileName(_path));
        ImGui.SameLine();
        if (ImGui.SmallButton("Reload")) {
            _reloadRequested = true;
            PrefabPreview.Load(_path);
        }
        ImGui.TextDisabled(ExplorerTab.GetDisplayPath(_path));

        DrawSoloView();

        if (_error is not null) {
            ImGui.TextWrapped(_error);
            ImGui.End();
            return;
        }

        if (ImGui.BeginChild("##PrefabTree")) {
            for (int i = 0; i < _roots.Count; i++)
                DrawGameObject(_roots[i], true);
        }
        ImGui.EndChild();

        ImGui.End();
    }

    /// <summary>The solo viewport: the prefab rendered alone with its own orbit camera.</summary>
    private void DrawSoloView () {
        Vector2 avail = ImGui.GetContentRegionAvail();
        if (avail.X < 16f || avail.Y < 16f) return;

        /// Half the panel, capped, so the JSON tree below keeps room. Rendered next frame.
        int width = (int)MathF.Max(16f, MathF.Floor(avail.X));
        int height = (int)MathF.Max(16f, MathF.Floor(MathF.Min(avail.Y*0.5f, 420f)));
        PreviewRenderSize = new Vector2(width, height);

        Vector2 imageSize = new(width, height);
        bool hasTexture = PrefabPreview.Texture != 0 && PrefabPreview.LastSize.X >= 1f;
        if (hasTexture) {
            imageSize = PrefabPreview.LastSize;
            ImGui.Image((IntPtr)PrefabPreview.Texture, imageSize, new Vector2(0, 1), new Vector2(1, 0));

            if (ImGui.IsItemHovered()) {
                Vector2 drag = ImGui.GetIO().MouseDelta;
                if (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right)
                    || ImGui.IsMouseDown(ImGuiMouseButton.Middle))
                    PrefabPreview.Rotate(drag.X, drag.Y);

                float wheel = ImGui.GetIO().MouseWheel;
                if (wheel != 0f) PrefabPreview.Zoom(wheel);
            }
        } else {
            Vector2 topLeft = ImGui.GetCursorScreenPos();
            ImGui.GetWindowDrawList().AddRectFilled(topLeft, topLeft + imageSize,
                ImGui.GetColorU32(new Vector4(0.06f, 0.06f, 0.07f, 1f)));
            ImGui.Dummy(imageSize);
        }

        ImGui.TextDisabled("Drag to orbit · Wheel to zoom");
        ImGui.Separator();
    }

    private static void EnsureLoaded () {
        if (_loaded && !_reloadRequested) return;
        _loaded = true;
        _reloadRequested = false;

        _byId = new();
        _roots.Clear();
        _children.Clear();
        _owner.Clear();
        _error = null;

        if (_path is null) return;

        try {
            if (!File.Exists(_path)) {
                _error = $"File not found: {_path}";
                return;
            }

            JObject json = JObject.Parse(File.ReadAllText(_path));
            if (json["Objects"] is not JArray objects) {
                _error = "Not a prefab or scene file (no Objects array).";
                return;
            }

            foreach (JObject entry in objects.OfType<JObject>()) {
                if (entry["$id"]?.Value<int>() is int id) _byId[id] = entry;
            }

            /// First map transforms to their GameObjects, then link children through Parent refs
            foreach (JObject entry in _byId.Values) {
                if (entry["Type"]?.Value<string>() != "GameObject") continue;
                if (entry["Transform"]?["$ref"]?.Value<int>() is int transformId) {
                    _owner[transformId] = entry["$id"]!.Value<int>();
                    _children[transformId] = new List<int>();
                }
            }

            foreach (JObject entry in _byId.Values) {
                if (entry["Type"]?.Value<string>() != "Transform") continue;
                if (entry["Parent"]?["$ref"]?.Value<int>() is not int parentId) continue;
                if (!_children.TryGetValue(parentId, out List<int>? siblings)) continue;
                if (entry["$id"]!.Value<int>() is int transformId && _owner.TryGetValue(transformId, out int goId))
                    siblings.Add(goId);
            }

            if (json["Roots"] is JArray roots) {
                foreach (JToken root in roots) {
                    if (root.Value<int>() is int id) _roots.Add(id);
                }
            }
        } catch (Exception ex) {
            _error = $"Could not read prefab: {ex.Message}";
        }
    }

    private static void DrawGameObject (int id, bool defaultOpen = false) {
        if (!_byId.TryGetValue(id, out JObject? entry)) return;

        ImGui.PushID(id);

        int transformId = entry["Transform"]?["$ref"]?.Value<int>() ?? -1;
        List<int> children = transformId >= 0 && _children.TryGetValue(transformId, out List<int>? list)
            ? list
            : new List<int>();
        JArray components = entry["Components"] as JArray ?? new JArray();

        bool hasContent = transformId >= 0 || 0 < components.Count || 0 < children.Count;
        ImGuiTreeNodeFlags flags = NodeFlags(hasContent, defaultOpen);

        string name = entry["Name"]?.Value<string>() ?? entry["Type"]?.Value<string>() ?? "GameObject";
        bool open = ImGui.TreeNodeEx(name, flags);

        if (open && hasContent) {
            if (transformId >= 0) DrawTransform(transformId);

            foreach (JToken componentRef in components) {
                if (componentRef.Value<int>() is int componentId) DrawComponent(componentId);
            }

            for (int i = 0; i < children.Count; i++) DrawGameObject(children[i]);

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private static void DrawTransform (int transformId) {
        if (!_byId.TryGetValue(transformId, out JObject? entry)) return;

        ImGui.PushID(transformId);
        bool open = ImGui.TreeNodeEx("Transform", NodeFlags(true));
        if (open) {
            DrawValue("Position", entry["LocalPosition"]);
            DrawValue("Rotation", entry["LocalEuler"]);
            DrawValue("Scale", entry["LocalScale"]);
            ImGui.TreePop();
        }
        ImGui.PopID();
    }

    private static void DrawComponent (int id) {
        if (!_byId.TryGetValue(id, out JObject? entry)) return;

        ImGui.PushID(id);

        string type = entry["Type"]?.Value<string>() ?? "Component";
        bool hasFields = entry.Properties().Any(property =>
            property.Name != "$id" && property.Name != "Type" && property.Name != "GameObject");

        bool open = ImGui.TreeNodeEx(type, NodeFlags(hasFields));
        if (open && hasFields) {
            foreach (JProperty property in entry.Properties()) {
                if (property.Name == "$id" || property.Name == "Type" || property.Name == "GameObject") continue;
                DrawValue(property.Name, property.Value);
            }
            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private static void DrawValue (string label, JToken? token) {
        string value = Format(token);
        ImGui.TextUnformatted(label + ":");
        ImGui.SameLine();
        ImGui.TextDisabled(value);
    }

    private static ImGuiTreeNodeFlags NodeFlags (bool hasContent, bool defaultOpen = false) {
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (!hasContent) flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;
        if (defaultOpen) flags |= ImGuiTreeNodeFlags.DefaultOpen;
        return flags;
    }

    private static string Format (JToken? token, int depth = 0) {
        if (token is null || token.Type == JTokenType.Null) return "null";
        if (depth > 3) return "…";

        switch (token) {
            case JValue value:
                return value.Type switch {
                    JTokenType.String => $"\"{value.Value<string>()}\"",
                    JTokenType.Boolean => value.Value<bool>() ? "true" : "false",
                    _ => value.ToString(),
                };
            case JObject obj:
                if (obj["$ref"] is JToken reference) return ResolveRef(reference.Value<int>());
                if (obj["Path"] is JToken assetPath) return assetPath.Value<string>() ?? "null";
                return obj["Type"]?.Value<string>() ?? "inline asset";
            case JArray array: {
                int shown = Math.Min(array.Count, 6);
                List<string> parts = new(shown);
                for (int i = 0; i < shown; i++) parts.Add(Format(array[i], depth + 1));
                return "[" + string.Join(", ", parts) + (array.Count > shown ? $", +{array.Count - shown}" : "") + "]";
            }
            default:
                return token.ToString();
        }
    }

    private static string ResolveRef (int id) {
        if (!_byId.TryGetValue(id, out JObject? entry)) return $"#ref {id}";
        string type = entry["Type"]?.Value<string>() ?? "object";
        switch (type) {
            case "GameObject":
                return $"GO {entry["Name"]?.Value<string>() ?? "?"}";
            case "Transform":
                return "Transform";
            default:
                return entry["Path"]?.Value<string>() ?? type;
        }
    }
}
