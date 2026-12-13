using ImGuiNET;
using System.Runtime.CompilerServices;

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
    /// <summary>Scene-view selection asks the tree to open its ancestors and scroll to it (item: focus selection in hierarchy).</summary>
    private static GameObject? _pendingReveal;
    private HashSet<GameObject>? _revealOpenAncestors;
    private GameObject? _revealScrollTarget;
    private string? _prefabToInstantiate;
    private Transform? _prefabParent;
    /// <summary>Substring filter for scene objects; empty shows the normal tree.</summary>
    private static string _search = string.Empty;
    private const int maxSearchResults = 200;

    /// <summary>Anchor for Shift range selection: the row last clicked without Shift.</summary>
    private GameObject? _selectionAnchor;
    /// <summary>Rows drawn in the previous frame, in order. Shift ranges follow what is
    /// actually visible (collapsed branches excluded), like Unity's tree selection.</summary>
    private readonly List<GameObject> _visibleOrderLast = new();
    private readonly List<GameObject> _visibleOrderCurrent = new();


    public void Draw () {
        /// Tighter gutters so the object list isn't padded away from the panel edges.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6f, 6f));
        ImGui.PushStyleVar(ImGuiStyleVar.IndentSpacing, 10f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4f, ImGui.GetStyle().FramePadding.Y));
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);

        EditorUI.DrawTabContext(this);

        Scene? scene = SceneManager.ActiveScene;
        if (scene is not null) {
            PreparePendingReveal();

            /// Scene name and object search share one toolbar row: two full-width fields
            /// stacked above the tree cost vertical space for no reason.
            float rowWidth = ImGui.GetContentRegionAvail().X;
            float spacing = ImGui.GetStyle().ItemSpacing.X;
            float searchWidth = MathF.Min(150f, MathF.Max(90f, rowWidth*0.45f));

            ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.AccentColor);
            string sceneName = scene.Name;
            ImGui.SetNextItemWidth(MathF.Max(60f, rowWidth - searchWidth - spacing));
            bool sceneNameChanged = ImGui.InputText("##SceneName", ref sceneName, 256);
            if (sceneNameChanged) {
                scene.Name = sceneName;
                scene.MarkDirty();
            }
            if (ImGui.IsItemDeactivatedAfterEdit()) Project.RenameSceneFile(scene);
            ImGui.PopStyleColor();

            ImGui.SameLine();
            ImGui.SetNextItemWidth(searchWidth);
            ImGui.InputTextWithHint("##HierarchySearch", "Search...", ref _search, 128);
            ImGui.Separator();

            string query = _search.Trim();
            _visibleOrderCurrent.Clear();
            if (query.Length == 0) {
                ImGui.Button("Scene Root", new System.Numerics.Vector2(-1f, 0f));
                DrawRootDropTarget();

                foreach (GameObject go in scene.GameObjects) {
                    if (go.Transform.Parent is null) DrawHierarchyNode(go);
                }
            } else {
                DrawSearchResults(scene, query);
            }
            _visibleOrderLast.Clear();
            _visibleOrderLast.AddRange(_visibleOrderCurrent);

            DrawEmptySpaceDropTarget();
            DrawAddGameObjectContext();
            ApplyPendingMutations();
            FinishPendingReveal();
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    /// <summary>
    /// Selecting an object in the scene view should show where it lives: open every ancestor
    /// and scroll the tree to its row. Called from the scene-click selection path.
    /// </summary>
    public static void Reveal (GameObject go) {
        if (go is null or { Destroyed: true }) return;
        _pendingReveal = go;
    }

    private void PreparePendingReveal () {
        if (_pendingReveal is not GameObject reveal) return;
        _pendingReveal = null;

        /// An object filtered out by the search has no row to scroll to; drop the filter then.
        string query = _search.Trim();
        if (query.Length > 0 && (reveal.Name is null || !reveal.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
            _search = string.Empty;

        _revealOpenAncestors ??= new HashSet<GameObject>();
        _revealOpenAncestors.Clear();
        for (Transform? ancestor = reveal.Transform.Parent; ancestor is not null; ancestor = ancestor.Parent)
            _revealOpenAncestors.Add(ancestor.gameObject);
        _revealScrollTarget = reveal;
    }

    private void FinishPendingReveal () {
        _revealOpenAncestors?.Clear();
        _revealScrollTarget = null;
    }

    /// <summary>Flat list of every scene object whose name matches the query.</summary>
    private void DrawSearchResults (Scene scene, string query) {
        int shown = 0;
        foreach (GameObject go in scene.GameObjects) {
            if (go.Name is null || !go.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            _visibleOrderCurrent.Add(go);

            ImGui.PushID(go.GetHashCode());

            /// Indent by depth so a result still hints at where it lives in the scene.
            int depth = 0;
            for (Transform? parent = go.Transform.Parent; parent is not null; parent = parent.Parent) depth++;
            float indent = depth * ImGui.GetStyle().IndentSpacing;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Min(indent, 80f));

            if (ImGui.Selectable(go.Name, Gizmos._gizmo_Selected.IsSelected(go)))
                HandleRowClick(go);

            if (_revealScrollTarget == go) {
                ImGui.SetScrollHereY(0.35f);
                _revealScrollTarget = null;
            }

            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                FocusOn(go);

            ImGui.PopID();

            if (maxSearchResults <= ++shown) break;
        }
        if (shown == 0) ImGui.TextDisabled("No matching objects");
    }

    /// <summary>Jumps the editor camera to an object, mirroring the camera focus shortcut.</summary>
    private static void FocusOn (GameObject go) {
        CameraEditor.Instance?.FocusAtPoint(go.Transform.Position);
    }

    /// <summary>Plain click selects, Ctrl toggles one object, Shift extends from the last
    /// plain click through every row currently visible — Unity-style multi-selection for
    /// the tree and for search results alike.</summary>
    private void HandleRowClick (GameObject go) {
        ImGuiIOPtr io = ImGui.GetIO();
        if (io.KeyShift && _selectionAnchor is { Destroyed: false } anchor && anchor != go) {
            SelectRange(anchor, go);
            return;
        }

        if (io.KeyCtrl) {
            Gizmos._gizmo_Selected.ToggleSelected(go);
            _selectionAnchor = go;
            return;
        }

        Gizmos._gizmo_Selected.UpdateSelected(go);
        _selectionAnchor = go;
    }

    /// <summary>Selects the anchor..clicked span of the tree. The clicked object becomes the
    /// primary selection, so the inspector and gizmo follow the row under the mouse.</summary>
    private void SelectRange (GameObject anchor, GameObject clicked) {
        int from = _visibleOrderLast.IndexOf(anchor);
        int to = _visibleOrderLast.IndexOf(clicked);
        if (from < 0 || to < 0) {
            /// The anchor scrolled out of view (collapsed parent, changed search): fall back
            /// to a plain click so shift never silently does nothing.
            Gizmos._gizmo_Selected.UpdateSelected(clicked);
            _selectionAnchor = clicked;
            return;
        }

        if (to < from) (from, to) = (to, from);
        List<GameObject> range = new(to - from + 1);
        for (int i = from; i <= to; i++)
            if (_visibleOrderLast[i] != clicked) range.Add(_visibleOrderLast[i]);
        range.Add(clicked);
        Gizmos._gizmo_Selected.SetSelection(range);
    }

    private void ApplyPendingMutations () {        if (_hasMoveRequest && _toMove is not null && _moveReference is not null) {
            GameObject moved = _toMove;
            Transform? oldParent = moved.Transform.Parent;
            int oldIndex = IndexInParent(moved, oldParent);
            MoveRelative(moved, _moveReference, _moveAfter);
            Transform? newParent = moved.Transform.Parent;
            int newIndex = IndexInParent(moved, newParent);
            SceneManager.ActiveScene?.MarkDirty();
            EditorHistory.Record($"hierarchy-move:{RuntimeHelpers.GetHashCode(moved)}",
                () => PlaceInParent(moved, oldParent, oldIndex),
                () => PlaceInParent(moved, newParent, newIndex));
            _toMove = null;
            _moveReference = null;
            _hasMoveRequest = false;
        }

        if (_hasReparentRequest && _toReparent is not null) {
            GameObject reparented = _toReparent;
            Transform? oldParent = reparented.Transform.Parent;
            int oldIndex = IndexInParent(reparented, oldParent);
            Transform? newParent = _newParent;
            reparented.Transform.Parent = newParent;
            int newIndex = IndexInParent(reparented, newParent);
            SceneManager.ActiveScene?.MarkDirty();
            EditorHistory.Record($"hierarchy-reparent:{RuntimeHelpers.GetHashCode(reparented)}",
                () => PlaceInParent(reparented, oldParent, oldIndex),
                () => PlaceInParent(reparented, newParent, newIndex));
            _toReparent = null;
            _newParent = null;
            _hasReparentRequest = false;
        }

        if (_toRemove is not null) {
            GameObject removed = _toRemove;
            if (Gizmos._gizmo_Selected.go_selected == removed) Gizmos._gizmo_Selected.UpdateSelected(null); /// needs a nullable param
            /// Snapshot before destroying so undo can rebuild an identical tree — components
            /// unregister and dispose on destroy, so the instance itself cannot come back.
            string? snapshot = SnapshotRoot(removed);
            Transform? oldParent = removed.Transform.Parent;
            int oldIndex = IndexInParent(removed, oldParent);
            removed.Destroy(); /// adjust to your API
            if (snapshot is not null) {
                GameObject? restored = null;
                EditorHistory.Record($"hierarchy-delete:{RuntimeHelpers.GetHashCode(removed)}",
                    () => {
                        restored = RestoreRoot(snapshot);
                        if (restored is not null) PlaceInParent(restored, oldParent, oldIndex);
                    },
                    () => { restored?.Destroy(); restored = null; });
            }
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
        _visibleOrderCurrent.Add(go);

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
        if (_revealOpenAncestors is not null && _revealOpenAncestors.Remove(go))
            ImGui.SetNextItemOpen(true);

        bool open = ImGui.TreeNodeEx(go.Name, flags);
        if (_revealScrollTarget == go) {
            ImGui.SetScrollHereY(0.35f);
            _revealScrollTarget = null;
        }
        Vector2 itemMin = ImGui.GetItemRectMin();
        Vector2 itemMax = ImGui.GetItemRectMax();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen())
            HandleRowClick(go);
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
            /// A new root lands at the end of the tree, usually below the fold.
            Reveal(root);
            SceneManager.ActiveScene?.MarkDirty();
            RecordCreation(root);
            return root;
        } catch (Exception ex) {
            Log.log($"Failed to instantiate prefab '{path}': {ex.Message}", LogType.error);
            return null;
        }
    }

    /// <summary>
    /// Undo support for object creation and deletion. A destroyed object cannot be reused
    /// (its components were unregistered and disposed), so the tree is serialized to a temp
    /// prefab before it is removed and rebuilt with the normal Prefab loader on undo.
    /// </summary>
    private static void RecordCreation (GameObject root) {
        string? snapshot = SnapshotRoot(root);
        if (snapshot is null) return;
        GameObject? current = root;
        EditorHistory.Record($"hierarchy-create:{RuntimeHelpers.GetHashCode(root)}",
            () => { current?.Destroy(); current = null; },
            () => { current = RestoreRoot(snapshot); });
    }

    private static string? SnapshotRoot (GameObject root) {
        try {
            string folder = Path.Combine(Path.GetTempPath(), "EngineEditorUndo");
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(file, Prefab.SerializeObjects(new List<GameObject> { root }));
            return file;
        } catch (Exception ex) {
            Log.log($"Undo snapshot failed for '{root.Name}': {ex.Message}", LogType.warning);
            return null;
        }
    }

    private static GameObject? RestoreRoot (string snapshotPath) {
        try {
            List<GameObject> roots = Prefab.LoadObjects(snapshotPath);
            if (roots.Count == 0) return null;
            GameObject root = roots[0];
            Gizmos._gizmo_Selected.UpdateSelected(root);
            Reveal(root);
            SceneManager.ActiveScene?.MarkDirty();
            return root;
        } catch (Exception ex) {
            Log.log($"Undo restore failed for '{snapshotPath}': {ex.Message}", LogType.error);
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

    /// <summary>Sibling index of an object, or -1 when it lives in another parent.</summary>
    private static int IndexInParent (GameObject gameObject, Transform? parent) {
        if (parent is not null) return parent.Children.IndexOf(gameObject.Transform);
        Scene? scene = SceneManager.ActiveScene;
        return scene?.GameObjects.IndexOf(gameObject) ?? -1;
    }

    /// <summary>Moves an object under a parent and restores its sibling index; used by undo.</summary>
    private static void PlaceInParent (GameObject gameObject, Transform? parent, int index) {
        gameObject.Transform.Parent = parent;
        Scene? scene = SceneManager.ActiveScene;
        if (index < 0) {
            SceneManager.ActiveScene?.MarkDirty();
            return;
        }
        if (parent is not null) parent.MoveChild(gameObject.Transform, index);
        else scene?.MoveGameObject(gameObject, index);
        SceneManager.ActiveScene?.MarkDirty();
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
            GameObject created = new GameObject();
            Gizmos._gizmo_Selected.UpdateSelected(created);
            RecordCreation(created);
        }

        if (ImGui.BeginMenu("Primitive")) {
            foreach (PrimitiveTypes primitive in Enum.GetValues<PrimitiveTypes>()) {
                if (primitive is PrimitiveTypes.GizmoCube or PrimitiveTypes.GizmoSphere
                    or PrimitiveTypes.GizmoCapsule or PrimitiveTypes.GizmoPlane)
                    continue; // editor-only wireframe handles are not scene primitives
                if (ImGui.MenuItem(primitive.ToString())) {
                    GameObject go = new GameObject(primitive, Vector3.Zero, Vector3.Zero, Vector3.One, primitive.ToString());
                    Gizmos._gizmo_Selected.UpdateSelected(go);
                    RecordCreation(go);
                }
            }
            ImGui.EndMenu();
        }
    }

}
