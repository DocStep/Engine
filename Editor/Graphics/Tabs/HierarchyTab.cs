using ImGuiNET;

namespace Editor.Graphics;


public class HierarchyTab : IEditorTab {

    public string Name { get; set; } = "Hierarchy";
    public bool isActive { get; set; } = true;

    /// Hierarchy mutations are deferred until after traversal to avoid changing child lists mid-iteration.
    private GameObject? _toRemove = null;
    private GameObject? _toReparent = null;
    private Transform? _newParent;
    private bool _hasReparentRequest;
    private GameObject? _toMove = null;
    private GameObject? _moveReference = null;
    private bool _moveAfter;
    private bool _hasMoveRequest;
    private GameObject? _expandOnNextFrame;
    private string? _prefabToInstantiate;
    private Transform? _prefabParent;


    public void Draw () {
        /// Tighter gutters so the object list isn't padded away from the panel edges.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 6f));
        ImGui.PushStyleVar(ImGuiStyleVar.IndentSpacing, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4f, ImGui.GetStyle().FramePadding.Y));
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        Scene? scene = SceneManager.ActiveScene;
        if (scene is not null) {
            ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.AccentColor);
            string sceneName = scene.Name;
            ImGui.SetNextItemWidth(-1);
            bool sceneNameChanged = ImGui.InputText("##SceneName", ref sceneName, 256);
            if (sceneNameChanged) {
                scene.Name = sceneName;
                scene.MarkDirty();
            }
            if (ImGui.IsItemDeactivatedAfterEdit()) Project.RenameSceneFile(scene);
            ImGui.PopStyleColor();
            ImGui.Separator();
            ImGui.Button("Scene Root", new System.Numerics.Vector2(-1f, 0f));
            DrawRootDropTarget();

            foreach (GameObject go in scene.GameObjects) {
                if (go.Transform.Parent is null) DrawHierarchyNode(go);
            }

            DrawEmptySpaceDropTarget();
            DrawAddGameObjectContext();
            ApplyPendingMutations();
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    private void ApplyPendingMutations () {
        if (_hasMoveRequest && _toMove is not null && _moveReference is not null) {
            MoveRelative(_toMove, _moveReference, _moveAfter);
            _toMove = null;
            _moveReference = null;
            _hasMoveRequest = false;
        }

        if (_hasReparentRequest && _toReparent is not null) {
            _toReparent.Transform.Parent = _newParent;
            _toReparent = null;
            _newParent = null;
            _hasReparentRequest = false;
        }

        if (_toRemove is not null) {
            if (Gizmos._gizmo_Selected.go_selected == _toRemove) Gizmos._gizmo_Selected.UpdateSelected(null); /// needs a nullable param
            _toRemove.Destroy(); /// adjust to your API
            _toRemove = null;
        }

        if (_prefabToInstantiate is not null) {
            InstantiatePrefab(_prefabToInstantiate, _prefabParent);
            _prefabToInstantiate = null;
            _prefabParent = null;
        }
    }

    /// <summary>Empty area below the tree: dropping there moves the object to the scene root.</summary>
    private void DrawEmptySpaceDropTarget () {
        Vector2 remaining = ImGui.GetContentRegionAvail();
        if (remaining.Y < 4f) return;

        ImGui.InvisibleButton("##HierarchyEmptySpace", new Vector2(-1f, remaining.Y));

        if (ImGui.BeginDragDropTarget()) {
            GameObject? dragged = EditorUI.AcceptGameObjectDragPayload(deliveryOnly: true);
            if (dragged is not null) QueueReparent(dragged, null);
            QueuePrefabDrop(null);
            ImGui.EndDragDropTarget();
        }

        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextItem("##HierarchyEmptyContext")) {
            DrawAddGameObjectMenu();
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();
    }
    private void DrawHierarchyNode (GameObject go) {
        ImGui.PushID(go.GetHashCode());

        /// Only objects with children get an unfold triangle; a leaf without one used to
        /// show a dead arrow that opened to nothing.
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (go.Transform.Children.Count == 0)
            flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;

        if (Gizmos._gizmo_Selected.IsSelected(go)) flags |= ImGuiTreeNodeFlags.Selected;
        if (_expandOnNextFrame == go) {
            ImGui.SetNextItemOpen(true);
            _expandOnNextFrame = null;
        }

        bool open = ImGui.TreeNodeEx(go.Name, flags);
        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen()) {
            if (ImGui.GetIO().KeyCtrl) Gizmos._gizmo_Selected.ToggleSelected(go);
            else Gizmos._gizmo_Selected.UpdateSelected(go);
        }
        if (ImGui.BeginDragDropSource()) {
            EditorUI.SetGameObjectDragPayload(go);
            ImGui.TextUnformatted(go.Name);
            ImGui.EndDragDropSource();
        }
        if (ImGui.BeginDragDropTarget()) {
            GameObject? dragged = EditorUI.AcceptGameObjectDragPayload(deliveryOnly: true);
            if (dragged is not null && dragged != go) {
                float height = MathF.Max(1f, itemMax.Y - itemMin.Y);
                float relative = (ImGui.GetIO().MousePos.Y - itemMin.Y)/height;
                if (relative < 0.25f) QueueMove(dragged, go, after: false);
                else if (relative > 0.75f) QueueMove(dragged, go, after: true);
                else if (CanSetParent(dragged, go)) {
                    QueueReparent(dragged, go.Transform);
                    _expandOnNextFrame = go;
                }
            }
            QueuePrefabDrop(go.Transform);
            ImGui.EndDragDropTarget();
        }

        DrawDropIndicator(itemMin, itemMax, hovered);

        /// must come right after the tree node, it attaches to the last item
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopupContextItem("##NodeContext")) {
            /// RMB also selects, like Unity
            Gizmos._gizmo_Selected.UpdateSelected(go);

            if (ImGui.MenuItem("Remove")) _toRemove = go;

            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();

        if (open && 0 < go.Transform.Children.Count) {
            for (int c = 0; c < go.Transform.Children.Count; c++) DrawHierarchyNode(go.Transform.Children[c].gameObject);
            ImGui.TreePop();
        }

        ImGui.PopID();
    }
    private void DrawRootDropTarget () {
        if (!ImGui.BeginDragDropTarget()) return;
        GameObject? dragged = EditorUI.AcceptGameObjectDragPayload(deliveryOnly: true);
        if (dragged is not null) QueueReparent(dragged, null);
        QueuePrefabDrop(null);
        ImGui.EndDragDropTarget();
    }
    private void QueuePrefabDrop (Transform? parent) {
        string? path = EditorUI.AcceptAssetPathDragPayload(deliveryOnly: true);
        if (path is null || !IsPrefabAssetPath(path)) return;
        _prefabToInstantiate = path;
        _prefabParent = parent;
    }
    public static bool IsPrefabAssetPath (string path) {
        if (path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase)) return true;
        string? directory = Path.GetDirectoryName(path);
        return directory is not null
            && string.Equals(Path.GetFileName(directory), "Prefabs", StringComparison.OrdinalIgnoreCase);
    }
    private void InstantiatePrefab (string path, Transform? parent) {
        InstantiatePrefabAsset(path, parent);
    }
    public static GameObject? InstantiatePrefabAsset (string path, Transform? parent = null, Vector3? worldPosition = null) {
        try {
            GameObject root = Prefab.Load(Path.GetFullPath(path));
            root.Transform.Parent = parent;
            if (worldPosition.HasValue) root.Transform.Position = worldPosition.Value;
            Gizmos._gizmo_Selected.UpdateSelected(root);
            SceneManager.ActiveScene?.MarkDirty();
            return root;
        } catch (Exception ex) {
            Log.log($"Failed to instantiate prefab '{path}': {ex.Message}", LogType.error);
            return null;
        }
    }
    private void QueueReparent (GameObject gameObject, Transform? parent) {
        _toReparent = gameObject;
        _newParent = parent;
        _hasReparentRequest = true;
    }
    private void QueueMove (GameObject gameObject, GameObject reference, bool after) {
        _toMove = gameObject;
        _moveReference = reference;
        _moveAfter = after;
        _hasMoveRequest = true;
        if (reference.Transform.Parent?.gameObject is GameObject parent) _expandOnNextFrame = parent;
    }
    /// <summary>Inserts the object next to a reference sibling, keeping its world transform.</summary>
    private static void MoveRelative (GameObject gameObject, GameObject reference, bool after) {
        if (gameObject == reference) return;

        Transform? parent = reference.Transform.Parent;
        if (parent is null) {
            Scene? scene = SceneManager.ActiveScene;
            if (scene is null) return;

            int target = SiblingTarget(scene.GameObjects.IndexOf(reference),
                scene.GameObjects.IndexOf(gameObject), after);
            if (target < 0) return;

            gameObject.Transform.Parent = null;
            scene.MoveGameObject(gameObject, target);
            return;
        }

        if (!CanSetParent(gameObject.Transform, parent)) return;

        int childTarget = SiblingTarget(parent.Children.IndexOf(reference.Transform),
            parent.Children.IndexOf(gameObject.Transform), after);
        if (childTarget < 0) return;

        gameObject.Transform.Parent = parent;
        parent.MoveChild(gameObject.Transform, childTarget);
    }
    /// <summary>Insert index for a sibling list, compensating for the dragged item being removed first.</summary>
    private static int SiblingTarget (int referenceIndex, int currentIndex, bool after) {
        if (referenceIndex < 0) return -1;
        int target = after ? referenceIndex + 1 : referenceIndex;
        if (0 <= currentIndex && currentIndex < target) target--;
        return target;
    }
    private static unsafe void DrawDropIndicator (Vector2 itemMin, Vector2 itemMax, bool hovered) {
        if (!hovered) return;
        if (ImGui.GetDragDropPayload().NativePtr == null) return;

        float height = MathF.Max(1f, itemMax.Y - itemMin.Y);
        float relative = (ImGui.GetIO().MousePos.Y - itemMin.Y)/height;
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();

        if (0.25f <= relative && relative <= 0.75f) {
            Vector4 accent = EditorUIStyle.AccentColor;
            drawList.AddRectFilled(itemMin, itemMax, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.25f)));
            return;
        }

        float y = relative < 0.25f ? itemMin.Y : itemMax.Y;
        drawList.AddLine(new Vector2(itemMin.X, y), new Vector2(itemMax.X, y),
            ImGui.GetColorU32(EditorUIStyle.AccentColor), 2f);
    }
    private static bool CanSetParent (GameObject child, GameObject parent) {
        if (child == parent) return false;
        return CanSetParent(child.Transform, parent.Transform);
    }
    private static bool CanSetParent (Transform child, Transform? parent) {
        for (Transform? ancestor = parent; ancestor is not null; ancestor = ancestor.Parent)
            if (ancestor == child) return false;
        return true;
    }

    public static void DrawAddGameObjectContext () {
        EditorUI.PushPopupStyle();
        if (!ImGui.BeginPopupContextWindow("##HierarchyContext", ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems)) {
            EditorUI.PopPopupStyle();
            return;
        }
        EditorUI.AutoClosePopup();

        DrawAddGameObjectMenu();
        ImGui.EndPopup();
        EditorUI.PopPopupStyle();
    }

    private static void DrawAddGameObjectMenu () {
        if (ImGui.MenuItem("Empty")) {
            Gizmos._gizmo_Selected.UpdateSelected(new GameObject());
        }

        if (ImGui.BeginMenu("Primitive")) {
            foreach (PrimitiveTypes primitive in Enum.GetValues<PrimitiveTypes>()) {
                if (primitive is PrimitiveTypes.GizmoCube or PrimitiveTypes.GizmoSphere
                    or PrimitiveTypes.GizmoCapsule or PrimitiveTypes.GizmoPlane)
                    continue; // editor-only wireframe handles are not scene primitives
                if (ImGui.MenuItem(primitive.ToString())) {
                    GameObject go = new GameObject(primitive, Vector3.Zero, Vector3.Zero, Vector3.One, primitive.ToString());
                    Gizmos._gizmo_Selected.UpdateSelected(go);
                }
            }
            ImGui.EndMenu();
        }
    }

}
