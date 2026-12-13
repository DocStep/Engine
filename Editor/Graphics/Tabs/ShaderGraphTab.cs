using ImGuiNET;
using Newtonsoft.Json;
using System.Linq;
using System.Text;

namespace Editor.Graphics.Tabs;

/// <summary>
/// Shader Graph: a Unity-style node canvas that generates GLSL. Nodes cover the common
/// building blocks (UV, Time, Value, Color, Texture, Noise, Fresnel, Multiply/Add/Lerp,
/// Split/Combine channel nodes, a free-form Custom Function block) and feed one Output
/// node. Save writes the generated fragment source plus a .shader asset that points at the
/// engine's standard instanced vertex shader, so a graph shader drops onto any MeshComponent
/// exactly like a text shader.
///
/// Canvas interaction: LMB selects, Ctrl+LMB toggles, dragging the title moves the
/// selection, dragging from an output socket links it to an input (valid targets light up
/// while dragging), dragging a link off an input detaches it for repurposing or removal,
/// clicking a link deletes it, middle-drag pans and the mouse wheel zooms around the pointer.
///
/// The graph is intentionally plain data (nodes, links, positions) — no reflection tricks —
/// so the JSON next to the generated source is the editable, diffable source of truth.
/// </summary>
public class ShaderGraphTab : IEditorTab {

    public string Name { get; set; } = "Shader Graph";
    /// On by default so the feature is discoverable; the Tabs menu can hide it again.
    public bool isActive { get; set; } = true;

    public enum NodeKind {
        Output, UV, Time, Value, Color, Texture, Noise, Fresnel, Multiply, Add, Lerp, Split, Combine, Custom,
    }

    public sealed class Node {
        public int Id;
        public NodeKind Kind;
        public Vector2 Position;
        public float Value = 1f;
        public float Value2 = 3f;             /// second scalar (lerp blend amount, fresnel power)
        public Vector3 Color = new(0.8f, 0.3f, 0.2f);
        public string Text = "return A*B;";    /// Custom Function body (GLSL)
    }

    public sealed class Link {
        public int FromNode;
        public int FromPort;
        public int ToNode;
        public int ToPort;
    }

    public sealed class Graph {
        public string Name = "NewGraph";
        public bool Lit = true;
        public List<Node> Nodes = new();
        public List<Link> Links = new();
    }

    private static Graph _graph = NewGraph();
    private static int _nextNodeId = 1;
    /// Multi-selection: every selected node id. LMB click replaces, Ctrl+LMB toggles, and
    /// dragging from empty canvas rubber-bands a rectangle over several nodes. Delete removes
    /// all of them, dragging a title bar moves all of them.
    private static readonly HashSet<int> _selectedNodes = new();
    private static Vector2 _pan;
    private static float _zoom = 1f;
    private static bool _panning;
    private static bool _draggingNodes;

    private static bool _marquee;
    private static Vector2 _marqueeStart;
    private static Vector2 _marqueeEnd;
    private static bool _marqueeAdditive;

    private static bool _draggingLink;
    private static int _dragFromNode = -1;
    private static int _dragFromPort;

    private static readonly List<(Rect rect, int node, int port, bool isOutput)> _portRects = new();
    private readonly record struct Rect (Vector2 Min, Vector2 Max) {
        public bool Contains (Vector2 p) => p.X >= Min.X && p.Y >= Min.Y && p.X <= Max.X && p.Y <= Max.Y;
    }

    private static string _saveFolder = "src/Shaders";
    private static string _openPath = "";
    private static string _status = "New graph — add nodes with the menu, then Save.";

    /// <summary>Search filter shared by the toolbar "Add node" popup and the canvas context menu.</summary>
    private static string _nodeSearch = string.Empty;
    /// <summary>Canvas-space point where a context-menu node should appear.</summary>
    private static Vector2 _createNodeAt;
    private static bool _createNodeAtMouse;

    private const float ZoomMin = 0.35f;
    private const float ZoomMax = 2.0f;

    private static Graph NewGraph () {
        Graph graph = new();
        Node output = new() { Id = 0, Kind = NodeKind.Output, Position = new Vector2(660, 220) };
        Node color = new() { Id = 1, Kind = NodeKind.Color, Position = new Vector2(360, 200) };
        graph.Nodes.Add(color);
        graph.Nodes.Add(output);
        graph.Links.Add(new Link { FromNode = 1, FromPort = 0, ToNode = 0, ToPort = 0 });
        return graph;
    }

    public void Draw () {
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);
        EditorUI.DrawTabContext(this);
        DrawToolbar();
        ImGui.Separator();
        DrawCanvas();
        ImGui.End();
    }

    private void DrawToolbar () {
        if (ImGui.Button("New")) {
            string before = SnapshotGraph();
            NewGraphInternal();
            RecordGraphEdit("shadergraph:new", before);
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120f);
        string graphName = _graph.Name;
        if (ImGui.InputText("Name", ref graphName, 96)) {
            string before = SnapshotGraph();
            _graph.Name = graphName;
            RecordGraphEdit("shadergraph:name", before);
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(160f);
        string folder = _saveFolder;
        if (ImGui.InputTextWithHint("Folder", "src/Shaders", ref folder, 256)) _saveFolder = folder;

        ImGui.SameLine();
        bool lit = _graph.Lit;
        if (ImGui.Checkbox("Lit", ref lit)) {
            string before = SnapshotGraph();
            _graph.Lit = lit;
            RecordGraphEdit("shadergraph:lit", before);
        }

        ImGui.SameLine();
        if (ImGui.Button("Add node")) {
            _nodeSearch = string.Empty;
            _createNodeAtMouse = false;
            ImGui.OpenPopup("##AddGraphNode");
        }
        DrawAddNodePopup();

        ImGui.SameLine();
        if (ImGui.Button("Save")) Save();

        ImGui.SameLine();
        if (ImGui.Button("Open")) ImGui.OpenPopup("##OpenGraph");
        if (ImGui.BeginPopup("##OpenGraph")) {
            ImGui.SetNextItemWidth(340f);
            ImGui.InputTextWithHint("##GraphPath", "path to .graph.json", ref _openPath, 512);
            if (ImGui.Button("Load") && File.Exists(_openPath)) Load(_openPath);
            ImGui.EndPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Delete node") && _selectedNodes.Count > 0)
            DeleteSelectedNodes();

        ImGui.SameLine();
        if (ImGui.Button("50%")) _zoom = 0.5f;
        ImGui.SameLine();
        if (ImGui.Button("100%")) _zoom = 1f;
        ImGui.SameLine();
        if (ImGui.Button("200%")) _zoom = 2f;

        ImGui.TextDisabled(_status);
    }

    private void DrawAddNodePopup () {
        EditorUI.PushPopupStyle();
        if (!ImGui.BeginPopup("##AddGraphNode")) {
            EditorUI.PopPopupStyle();
            return;
        }
        DrawNodeCreationList();
        ImGui.EndPopup();
        EditorUI.PopPopupStyle();
    }

    /// <summary>Search field plus the node list, shared by the toolbar popup and the canvas menu.</summary>
    private static void DrawNodeCreationList () {
        ImGui.SetNextItemWidth(200f);
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("##NodeSearch", "Search nodes...", ref _nodeSearch, 64);

        string query = _nodeSearch.Trim();
        int shown = 0;
        foreach (NodeKind kind in Enum.GetValues<NodeKind>()) {
            if (kind == NodeKind.Output) continue;
            string label = NodeDisplayName(kind);
            if (query.Length > 0
                && !label.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !kind.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            if (ImGui.MenuItem(label)) {
                AddNode(kind);
                ImGui.CloseCurrentPopup();
            }
            shown++;
        }
        if (shown == 0) ImGui.TextDisabled("No matching nodes");
    }

    private static string NodeDisplayName (NodeKind kind) => kind switch {
        NodeKind.UV => "UV",
        NodeKind.Time => "Time",
        NodeKind.Value => "Value (float)",
        NodeKind.Color => "Color",
        NodeKind.Texture => "Texture sample",
        NodeKind.Noise => "Noise (fbm)",
        NodeKind.Fresnel => "Fresnel",
        NodeKind.Multiply => "Multiply",
        NodeKind.Add => "Add",
        NodeKind.Lerp => "Lerp",
        NodeKind.Split => "Split (RGB)",
        NodeKind.Combine => "Combine (RGB)",
        NodeKind.Custom => "Custom Function",
        _ => kind.ToString(),
    };

    private static void AddNode (NodeKind kind) {
        string before = SnapshotGraph();
        Vector2 position;
        if (_createNodeAtMouse) {
            /// Created from the canvas context menu: appear where the user right-clicked.
            position = Vector2.Max(_createNodeAt - new Vector2(85f, 12f), Vector2.Zero);
        } else {
            /// Stagger new nodes so a burst of additions does not stack invisibly.
            position = new Vector2(120f + (_graph.Nodes.Count % 4)*26f, 120f + (_graph.Nodes.Count % 6)*26f) - _pan;
        }
        _createNodeAtMouse = false;
        _graph.Nodes.Add(new Node { Id = _nextNodeId++, Kind = kind, Position = position });
        _selectedNodes.Clear();
        _selectedNodes.Add(_graph.Nodes[^1].Id);
        RecordGraphEdit($"shadergraph:add:{_graph.Nodes[^1].Id}", before);
    }

    private void DeleteSelectedNodes () {
        string before = SnapshotGraph();
        /// The Output node is the graph's root: keep it even when it is part of the selection.
        _graph.Nodes.RemoveAll(node => _selectedNodes.Contains(node.Id) && node.Kind != NodeKind.Output);
        HashSet<int> remaining = _graph.Nodes.Select(node => node.Id).ToHashSet();
        _selectedNodes.RemoveWhere(id => !remaining.Contains(id));
        _graph.Links.RemoveAll(link => !remaining.Contains(link.FromNode) || !remaining.Contains(link.ToNode));
        _status = "Deleted selected nodes.";
        RecordGraphEdit("shadergraph:delete", before);
    }

    private static bool IsSelected (int id) => _selectedNodes.Contains(id);

    /// <summary>
    /// Undo/redo for graph edits snapshots the whole graph as JSON. Nodes, links and their
    /// parameters are one compact serializable object, so one snapshot pair per gesture is
    /// simpler and safer than a bespoke command for every mutation site (and no mutation can
    /// be forgotten). <see cref="_editBefore"/> holds the state captured when a gesture starts.
    /// </summary>
    private static string _editBefore = "";

    private static string SnapshotGraph () => JsonConvert.SerializeObject(_graph);

    private static void RecordGraphEdit (string key, string before) {
        string after = SnapshotGraph();
        if (string.Equals(after, before, StringComparison.Ordinal)) return;
        EditorHistory.Record(key, () => RestoreGraph(before), () => RestoreGraph(after));
    }

    private static void RestoreGraph (string json) {
        Graph? graph = JsonConvert.DeserializeObject<Graph>(json);
        if (graph is null) return;
        _graph = graph;
        HashSet<int> ids = graph.Nodes.Select(node => node.Id).ToHashSet();
        _selectedNodes.RemoveWhere(id => !ids.Contains(id));
        _nextNodeId = Math.Max(1, (graph.Nodes.Count == 0 ? 0 : graph.Nodes.Max(node => node.Id)) + 1);
        _draggingNodes = false;
        _draggingLink = false;
        _status = "Graph restored.";
    }

    private void DrawCanvas () {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0f, 0f));
        Vector2 avail = ImGui.GetContentRegionAvail();
        ImGui.BeginChild("##GraphCanvas", new Vector2(0, MathF.Max(200f, avail.Y)), ImGuiChildFlags.None,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoMove);
        ImGui.PopStyleVar();

        Vector2 canvasOrigin = ImGui.GetCursorScreenPos();
        Vector2 canvasSize = ImGui.GetContentRegionAvail();
        ImDrawListPtr draw = ImGui.GetWindowDrawList();

        ImGuiIOPtr io = ImGui.GetIO();
        Vector2 mouse = ImGui.GetMousePos();
        bool ctrl = io.KeyCtrl;
        /// Canvas input is read from the raw mouse state against rects computed right here,
        /// never from per-node ImGui items: an invisible button covering the canvas used to
        /// claim every press before the nodes were submitted, so nodes could not be dragged
        /// and the leftovers made clicks behave differently depending on what was on top.
        bool canvasHovered = ImGui.IsWindowHovered();

        /// Wheel zoom, anchored on the graph point under the pointer so it stays put — the
        /// Unity/Blender feel. (NoScrollWithMouse keeps the wheel free for this.)
        if (canvasHovered && io.MouseWheel != 0f) {
            float newZoom = Math.Clamp(_zoom*(io.MouseWheel > 0f ? 1.12f : 1f/1.12f), ZoomMin, ZoomMax);
            if (newZoom != _zoom) {
                Vector2 anchor = (mouse - canvasOrigin)/_zoom - _pan;
                _zoom = newZoom;
                _pan = (mouse - canvasOrigin)/_zoom - anchor;
            }
        }
        float z = _zoom;

        /// Pan: middle-drag anywhere on the canvas.
        if (canvasHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Middle)) _panning = true;
        if (_panning) {
            /// Pan in canvas units so the graph follows the cursor at any zoom: at 200% the
            /// same pixel drag must travel half the canvas distance it does at 50%.
            _pan += io.MouseDelta/z;
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Middle)) _panning = false;
        }

        /// Canvas-space -> screen. Everything below (layout, hit tests, paint) goes through
        /// this one transform so zoomed nodes, sockets and links can never disagree.
        Vector2 ToScreen (Vector2 canvasPoint) => canvasOrigin + (canvasPoint + _pan)*z;

        /// Node rectangles in paint order (last = topmost) and every port hit box, from the
        /// same layout the draw pass uses.
        List<(Rect Rect, int Id)> nodeRects = new(_graph.Nodes.Count);
        _portRects.Clear();
        foreach (Node node in _graph.Nodes) {
            Vector2 min = ToScreen(node.Position);
            nodeRects.Add((new Rect(min, min + NodeSize(node)*z), node.Id));
            int inputs = InputCount(node.Kind);
            for (int port = 0; port < inputs; port++) {
                Vector2 center = min + new Vector2(0f, (StaticPortY(port))*z);
                _portRects.Add((new Rect(center - new Vector2(7f, 7f), center + new Vector2(7f, 7f)), node.Id, port, false));
            }
            for (int port = 0; port < OutputCount(node.Kind); port++) {
                Vector2 center = min + new Vector2(NodeSize(node).X*z, StaticPortY(port)*z);
                _portRects.Add((new Rect(center - new Vector2(7f, 7f), center + new Vector2(7f, 7f)), node.Id, port, true));
            }
        }

        /// The socket under the pointer, used to highlight what is about to be grabbed or
        /// dropped on.
        (int node, int port, bool isOutput)? hoverPort = null;
        foreach ((Rect rect, int hitNode, int hitPort, bool isOutput) in _portRects) {
            if (rect.Contains(mouse)) {
                hoverPort = (hitNode, hitPort, isOutput);
                break;
            }
        }

        /// All interaction is resolved before the draw passes, so a dragged node and its links
        /// move in the same frame instead of the curves trailing one frame behind.
        if (canvasHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) {
            if (hoverPort is { isOutput: false } inputHit) {
                /// Pressing an input socket that already has a link picks that link up: drop
                /// it on another socket to move it, release on empty space to delete it.
                int linkIndex = _graph.Links.FindIndex(link => link.ToNode == inputHit.node && link.ToPort == inputHit.port);
                if (0 <= linkIndex) {
                    _editBefore = SnapshotGraph();
                    Link existing = _graph.Links[linkIndex];
                    _graph.Links.RemoveAt(linkIndex);
                    _draggingLink = true;
                    _dragFromNode = existing.FromNode;
                    _dragFromPort = existing.FromPort;
                    _status = "Link picked up — drop on an input socket, or release on empty space to delete it.";
                }
            } else if (hoverPort is { } outputHit) {
                /// Drag from an output dot to an input dot to link.
                _editBefore = SnapshotGraph();
                _draggingLink = true;
                _dragFromNode = outputHit.node;
                _dragFromPort = outputHit.port;
            } else {
                int hit = TopmostNodeAt(nodeRects, mouse);
                Node? hitInfo = _graph.Nodes.FirstOrDefault(node => node.Id == hit);
                if (hitInfo is not null && !OnNodeBody(hitInfo, mouse, canvasOrigin)) {
                    /// Click a node to select it (Ctrl toggles into the selection). Clicking a
                    /// selected node keeps the group, and the press then drags all of it.
                    if (ctrl) {
                        if (!_selectedNodes.Add(hit)) _selectedNodes.Remove(hit);
                    } else if (!IsSelected(hit) || _selectedNodes.Count <= 1) {
                        _selectedNodes.Clear();
                        _selectedNodes.Add(hit);
                    }
                    if (IsSelected(hit)) {
                        if (!_draggingNodes) _editBefore = SnapshotGraph();
                        _draggingNodes = true;
                    }
                } else if (hitInfo is not null) {
                    /// Body widgets (sliders, colour pickers, text) own their own clicks.
                    if (!IsSelected(hit)) {
                        _selectedNodes.Clear();
                        _selectedNodes.Add(hit);
                    }
                } else if (LinkAt(mouse, canvasOrigin) is { } linkHit) {
                    /// A connection is itself clickable: click it to delete it. (Nodes take
                    /// priority above, so a link passing under a node is safe to click on.)
                    string before = SnapshotGraph();
                    _graph.Links.RemoveAt(linkHit);
                    _status = "Deleted link — drag from a node's output socket to make a new one.";
                    RecordGraphEdit("shadergraph:unlink", before);
                } else {
                    /// Empty canvas: rubber-band; a click without a drag clears the selection.
                    _marquee = true;
                    _marqueeStart = mouse;
                    _marqueeEnd = mouse;
                    _marqueeAdditive = ctrl;
                    if (!ctrl) _selectedNodes.Clear();
                }
            }
        }

        /// Dragging moves every selected node by this frame's mouse delta.
        if (_draggingNodes) {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left)) {
                Vector2 delta = io.MouseDelta/z;
                if (delta != Vector2.Zero) {
                    foreach (Node node in _graph.Nodes)
                        if (IsSelected(node.Id)) node.Position += delta;
                    RecordGraphEdit("shadergraph:move", _editBefore);
                }
            } else {
                _draggingNodes = false;
            }
        }

        if (_marquee) {
            _marqueeEnd = mouse;
            if (ImGui.IsMouseReleased(ImGuiMouseButton.Left)) {
                _marquee = false;
                Vector2 bandMin = Vector2.Min(_marqueeStart, _marqueeEnd);
                Vector2 bandMax = Vector2.Max(_marqueeStart, _marqueeEnd);
                /// A click without a meaningful drag is just "clicked empty space".
                if (36f < (bandMax - bandMin).LengthSquared()) {
                    if (!_marqueeAdditive) _selectedNodes.Clear();
                    foreach ((Rect rect, int id) in nodeRects) {
                        if (rect.Max.X < bandMin.X || rect.Min.X > bandMax.X) continue;
                        if (rect.Max.Y < bandMin.Y || rect.Min.Y > bandMax.Y) continue;
                        _selectedNodes.Add(id);
                    }
                }
            }
        }

        if (_draggingLink) {
            if (ImGui.IsMouseReleased(ImGuiMouseButton.Left)) {
                bool connected = false;
                foreach ((Rect rect, int node, int port, bool isOutput) in _portRects) {
                    if (isOutput || node == _dragFromNode || !rect.Contains(mouse)) continue;
                    _graph.Links.RemoveAll(link => link.ToNode == node && link.ToPort == port);
                    _graph.Links.Add(new Link { FromNode = _dragFromNode, FromPort = _dragFromPort, ToNode = node, ToPort = port });
                    connected = true;
                    break;
                }
                _status = connected ? "Connected." : "Link removed.";
                _draggingLink = false;
                RecordGraphEdit("shadergraph:link", _editBefore);
            } else if (ImGui.IsKeyPressed(ImGuiKey.Escape)) {
                _draggingLink = false;
                _status = "Link cancelled.";
                RecordGraphEdit("shadergraph:link", _editBefore);
            }
        }

        DrawGrid(draw, canvasOrigin, canvasSize, z);

        /// Background for each node, then widgets on top. Ports are collected first so a link
        /// can be drawn from any output to any input in one pass.
        foreach (Node node in _graph.Nodes) {
            Vector2 nodeMin = ToScreen(node.Position);
            Vector2 nodeSize = NodeSize(node)*z;
            draw.AddRectFilled(nodeMin, nodeMin + nodeSize,
                ImGui.GetColorU32(IsSelected(node.Id) ? ImGuiCol.FrameBgActive : ImGuiCol.FrameBg),
                6f*z);
            if (IsSelected(node.Id))
                draw.AddRect(nodeMin, nodeMin + nodeSize, ImGui.GetColorU32(EditorUIStyle.AccentColor), 6f*z, 0, 1.5f);
            draw.AddRectFilled(nodeMin, nodeMin + new Vector2(nodeSize.X, 24f*z),
                ImGui.GetColorU32(NodeTitleColor(node.Kind)), 6f*z, ImDrawFlags.RoundCornersTop);
            draw.AddText(ImGui.GetFont(), MathF.Max(8f, ImGui.GetFontSize()*z), nodeMin + new Vector2(8f*z, 4f*z),
                ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), node.Kind.ToString());
        }

        DrawLinks(draw, canvasOrigin, nodeRects, hoverPort);

        foreach (Node node in _graph.Nodes)
            DrawNode(node, canvasOrigin, hoverPort);

        /// Pending connection follows the mouse; the offset matches where the output dot is
        /// drawn so the curve starts on the dot and stays attached while the node is dragged.
        if (_draggingLink) {
            Node? dragFrom = _graph.Nodes.FirstOrDefault(n => n.Id == _dragFromNode);
            if (dragFrom is null) {
                _draggingLink = false;
            } else {
                Vector2 from = OutputPortCenter(dragFrom, _dragFromPort, canvasOrigin);
                uint wire = DropTargetAt(hoverPort, mouse) is not null
                    ? ImGui.GetColorU32(new Vector4(0.45f, 0.90f, 0.52f, 1f))
                    : ImGui.GetColorU32(EditorUIStyle.AccentColor);
                draw.AddBezierCubic(from, from + new Vector2(60f*z, 0f), mouse - new Vector2(60f*z, 0f), mouse,
                    wire, 2.5f);
            }
        }

        /// Rubber band over the nodes while the left button is held.
        if (_marquee) {
            Vector2 bandMin = Vector2.Min(_marqueeStart, _marqueeEnd);
            Vector2 bandMax = Vector2.Max(_marqueeStart, _marqueeEnd);
            draw.AddRectFilled(bandMin, bandMax, ImGui.GetColorU32(EditorUIStyle.AccentColor with { W = 0.12f }));
            draw.AddRect(bandMin, bandMax, ImGui.GetColorU32(EditorUIStyle.AccentColor), 0f, 0, 1.2f);
        }

        /// Del / Backspace remove the selection — but only when no text field is active
        /// (the Custom Function body and the search box both take those keys).
        if (!ImGui.GetIO().WantTextInput
            && (canvasHovered || ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            && (ImGui.IsKeyPressed(ImGuiKey.Delete) || ImGui.IsKeyPressed(ImGuiKey.Backspace))) {
            DeleteSelectedNodes();
        }

        /// RMB selects the node under the pointer; on empty space it opens the searchable
        /// node creation menu at the pointer.
        if (canvasHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right)) {
            int hit = TopmostNodeAt(nodeRects, ImGui.GetMousePos());
            if (0 <= hit) {
                _selectedNodes.Clear();
                _selectedNodes.Add(hit);
            } else {
                _nodeSearch = string.Empty;
                _createNodeAt = (ImGui.GetMousePos() - canvasOrigin)/z - _pan;
                _createNodeAtMouse = true;
                ImGui.OpenPopup("##GraphCanvasContext");
            }
        }
        EditorUI.PushPopupStyle();
        if (ImGui.BeginPopup("##GraphCanvasContext")) {
            DrawNodeCreationList();
            ImGui.EndPopup();
        }
        EditorUI.PopPopupStyle();

        ImGui.EndChild();
    }

    /// <summary>Y offset (canvas units) of a port row's centre inside a node.</summary>
    private static float StaticPortY (int port) => 34f + port*24f + 8f;

    /// <summary>Index of the last-drawn (topmost) node containing the point, or -1.</summary>
    private static int TopmostNodeAt (List<(Rect Rect, int Id)> rects, Vector2 point) {
        for (int i = rects.Count - 1; 0 <= i; i--) {
            if (rects[i].Rect.Contains(point)) return rects[i].Id;
        }
        return -1;
    }

    private static Vector4 NodeTitleColor (NodeKind kind) => kind switch {
        NodeKind.Output => new Vector4(0.35f, 0.55f, 0.85f, 1f),
        NodeKind.Texture => new Vector4(0.22f, 0.62f, 0.55f, 1f),
        NodeKind.Noise => new Vector4(0.42f, 0.40f, 0.75f, 1f),
        NodeKind.Custom => new Vector4(0.62f, 0.38f, 0.30f, 1f),
        NodeKind.Color => new Vector4(0.58f, 0.34f, 0.46f, 1f),
        NodeKind.Split or NodeKind.Combine => new Vector4(0.48f, 0.45f, 0.28f, 1f),
        _ => new Vector4(0.32f, 0.38f, 0.45f, 1f),
    };

    private static int InputCount (NodeKind kind) => kind switch {
        NodeKind.Output => 2,
        NodeKind.Noise or NodeKind.Texture => 1,
        NodeKind.Fresnel => 0,
        NodeKind.Split => 1,
        NodeKind.Combine => 3,
        NodeKind.Multiply or NodeKind.Add or NodeKind.Custom => 2,
        NodeKind.Lerp => 3,
        _ => 0,
    };

    /// <summary>
    /// Output sockets: Split emits one per channel, the Output node is the graph root and
    /// emits nothing, everything else one value.
    /// </summary>
    private static int OutputCount (NodeKind kind) => kind switch {
        NodeKind.Output => 0,
        NodeKind.Split => 3,
        _ => 1,
    };

    private static bool HasOutput (NodeKind kind) => OutputCount(kind) > 0;

    private static string InputLabel (NodeKind kind, int port) => kind switch {
        NodeKind.Output => port == 0 ? "Color" : "Alpha",
        NodeKind.Noise or NodeKind.Texture or NodeKind.Split => "UV",
        NodeKind.Multiply or NodeKind.Add or NodeKind.Custom => port == 0 ? "A" : "B",
        NodeKind.Lerp => port switch { 0 => "A", 1 => "B", _ => "T" },
        NodeKind.Combine => port switch { 0 => "R", 1 => "G", _ => "B" },
        _ => "In",
    };

    private static string OutputLabel (NodeKind kind, int port) => kind switch {
        NodeKind.Split => port switch { 0 => "R", 1 => "G", _ => "B" },
        _ => "",
    };

    private static Vector2 NodeSize (Node node) {
        int rows = Math.Max(InputCount(node.Kind), OutputCount(node.Kind));
        float height = 34f + rows*24f + BodyHeight(node) + 12f;
        if (HasOutput(node.Kind)) height = MathF.Max(height, 34f + 24f + 12f);
        float width = node.Kind == NodeKind.Custom ? 220f : 170f;
        return new Vector2(width, height);
    }

    private static float BodyHeight (Node node) => node.Kind switch {
        NodeKind.Custom => 64f,
        NodeKind.Value or NodeKind.Color or NodeKind.Fresnel or NodeKind.Lerp => 30f,
        _ => 0f,
    };

    /// <summary>
    /// True when a point over the node falls in its widget body rather than the title strip
    /// or port rows. Body widgets are real ImGui items and keep their own clicks, so the
    /// canvas must not start a node drag (or anything else) on them.
    /// </summary>
    private static bool OnNodeBody (Node node, Vector2 point, Vector2 canvasOrigin) {
        float height = BodyHeight(node);
        if (height <= 0f) return false;
        Vector2 min = canvasOrigin + (node.Position + _pan + new Vector2(8f, 34f + InputCount(node.Kind)*24f))*_zoom;
        Vector2 max = min + new Vector2((NodeSize(node).X - 16f)*_zoom, height*_zoom);
        return new Rect(min - new Vector2(2f, 2f), max + new Vector2(2f, 2f)).Contains(point);
    }

    private Vector2 InputPortCenter (Node node, int port, Vector2 canvasOrigin)
        => canvasOrigin + (node.Position + _pan)*_zoom + new Vector2(0f, StaticPortY(port)*_zoom);

    private Vector2 OutputPortCenter (Node node, int port, Vector2 canvasOrigin)
        => canvasOrigin + (node.Position + _pan)*_zoom + new Vector2(NodeSize(node).X*_zoom, StaticPortY(port)*_zoom);

    private void DrawNode (Node node, Vector2 canvasOrigin, (int node, int port, bool isOutput)? hoverPort) {
        Vector2 nodeMin = canvasOrigin + (node.Position + _pan)*_zoom;
        Vector2 size = NodeSize(node)*_zoom;
        float z = _zoom;
        float radius = MathF.Max(3.5f, 5f*z);
        Vector2 mouse = ImGui.GetMousePos();

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        int inputs = InputCount(node.Kind);
        for (int port = 0; port < inputs; port++) {
            Vector2 center = InputPortCenter(node, port, canvasOrigin);
            bool hovered = hoverPort is { } h && h.node == node.Id && h.port == port && !h.isOutput
                && (mouse - center).LengthSquared() <= 18f*18f;
            bool validDrop = _draggingLink && node.Id != _dragFromNode;
            draw.AddCircleFilled(center, radius, ImGui.GetColorU32(ImGuiCol.ButtonActive));
            if (hovered)
                draw.AddCircle(center, radius + 3.5f*z,
                    ImGui.GetColorU32(validDrop ? new Vector4(0.35f, 0.95f, 0.45f, 1f) : EditorUIStyle.AccentColor), 0, 2f);
            else if (validDrop)
                draw.AddCircle(center, radius + 4f*z, ImGui.GetColorU32(new Vector4(0.45f, 0.90f, 0.52f, 0.45f)), 0, 1.4f);
            draw.AddText(center + new Vector2(10f, -ImGui.GetTextLineHeight()*0.5f),
                ImGui.GetColorU32(ImGuiCol.Text), InputLabel(node.Kind, port));
        }

        for (int port = 0; port < OutputCount(node.Kind); port++) {
            Vector2 center = OutputPortCenter(node, port, canvasOrigin);
            bool hovered = hoverPort is { } h && h.node == node.Id && h.port == port && h.isOutput
                && (mouse - center).LengthSquared() <= 18f*18f;
            draw.AddCircleFilled(center, radius,
                ImGui.GetColorU32(new Vector4(0.45f, 0.85f, 0.55f, 1f)));
            if (hovered)
                draw.AddCircle(center, radius + 3.5f*z, ImGui.GetColorU32(EditorUIStyle.AccentColor), 0, 2f);
            string label = OutputLabel(node.Kind, port);
            if (label.Length > 0)
                draw.AddText(center + new Vector2(-22f*z, -ImGui.GetTextLineHeight()*0.5f),
                    ImGui.GetColorU32(ImGuiCol.Text), label);
        }

        /// Body widgets, positioned inside the node. They are real ImGui items so typing and
        /// colour picking feel native. At low zoom they are hidden: ImGui items cannot scale,
        /// so they would spill out of their shrunken node.
        if (z < 0.7f) return;
        float bodyTop = nodeMin.Y + (34f + inputs*24f)*z;
        float bodyLeft = nodeMin.X + 8f*z;
        float bodyWidth = size.X - 16f*z;
        ImGui.PushID($"nodeBody{node.Id}");
        /// Snapshot before the widgets run so any change below can record one undo step.
        string bodyBefore = SnapshotGraph();
        switch (node.Kind) {
            case NodeKind.Value: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                float value = node.Value;
                if (ImGui.DragFloat("##value", ref value, 0.01f)) {
                    node.Value = value;
                    RecordGraphEdit($"shadergraph:param:{node.Id}:value", bodyBefore);
                }
                break;
            }
            case NodeKind.Color: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                Vector3 color = node.Color;
                if (ImGui.ColorEdit3("##color", ref color,
                        ImGuiColorEditFlags.DisplayRGB | ImGuiColorEditFlags.Float)) {
                    node.Color = color;
                    RecordGraphEdit($"shadergraph:param:{node.Id}:color", bodyBefore);
                }
                break;
            }
            case NodeKind.Fresnel: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                float power = node.Value2;
                if (ImGui.DragFloat("##power", ref power, 0.05f, 0.25f, 16f)) {
                    node.Value2 = power;
                    RecordGraphEdit($"shadergraph:param:{node.Id}:power", bodyBefore);
                }
                break;
            }
            case NodeKind.Lerp: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                float blend = node.Value;
                if (ImGui.DragFloat("##blend", ref blend, 0.01f, 0f, 1f)) {
                    node.Value = blend;
                    RecordGraphEdit($"shadergraph:param:{node.Id}:blend", bodyBefore);
                }
                break;
            }
            case NodeKind.Custom: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                string text = node.Text;
                if (ImGui.InputTextMultiline("##body", ref text, 2048, new Vector2(bodyWidth, 64f))) {
                    node.Text = text;
                    RecordGraphEdit($"shadergraph:param:{node.Id}:text", bodyBefore);
                }
                break;
            }
        }
        ImGui.PopID();
    }

    private void DrawLinks (ImDrawListPtr draw, Vector2 canvasOrigin, List<(Rect Rect, int Id)> nodeRects,
            (int node, int port, bool isOutput)? hoverPort) {
        Vector2 mouse = ImGui.GetMousePos();
        float z = _zoom;
        bool canHover = !_draggingLink && ImGui.IsWindowHovered() && TopmostNodeAt(nodeRects, mouse) < 0;
        foreach (Link link in _graph.Links) {
            Node? from = _graph.Nodes.FirstOrDefault(node => node.Id == link.FromNode);
            Node? to = _graph.Nodes.FirstOrDefault(node => node.Id == link.ToNode);
            if (from is null || to is null) continue;
            Vector2 start = OutputPortCenter(from, link.FromPort, canvasOrigin);
            Vector2 end = InputPortCenter(to, link.ToPort, canvasOrigin);
            Vector2 control = new(70f*z, 0f);
            bool hovered = canHover && BezierHit(start, start + control, end - control, end, mouse, 7f);
            if (hovered)
                draw.AddBezierCubic(start, start + control, end - control, end,
                    ImGui.GetColorU32(EditorUIStyle.AccentColor), 3.2f);
            else
                draw.AddBezierCubic(start, start + control, end - control, end,
                    ImGui.GetColorU32(new Vector4(0.65f, 0.70f, 0.78f, 0.9f)), 2.2f);
        }
    }

    /// <summary>Index of the link whose curve passes within a few pixels of the point.</summary>
    private int? LinkAt (Vector2 point, Vector2 canvasOrigin) {
        float z = _zoom;
        for (int i = _graph.Links.Count - 1; 0 <= i; i--) {
            Link link = _graph.Links[i];
            Node? from = _graph.Nodes.FirstOrDefault(node => node.Id == link.FromNode);
            Node? to = _graph.Nodes.FirstOrDefault(node => node.Id == link.ToNode);
            if (from is null || to is null) continue;
            Vector2 start = OutputPortCenter(from, link.FromPort, canvasOrigin);
            Vector2 end = InputPortCenter(to, link.ToPort, canvasOrigin);
            Vector2 control = new(70f*z, 0f);
            if (BezierHit(start, start + control, end - control, end, point, 7f)) return i;
        }
        return null;
    }

    /// <summary>Distance from a point to a cubic bezier, sampled finely enough for a 7 px hit radius.</summary>
    private static bool BezierHit (Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, Vector2 point, float radius) {
        const int steps = 28;
        Vector2 previous = p0;
        for (int i = 1; i <= steps; i++) {
            float t = i/(float)steps;
            float u = 1f - t;
            Vector2 current = u*u*u*p0 + 3f*u*u*t*p1 + 3f*u*t*t*p2 + t*t*t*p3;
            float distance = SegmentDistance(previous, current, point);
            if (distance <= radius) return true;
            previous = current;
        }
        return false;
    }

    private static float SegmentDistance (Vector2 a, Vector2 b, Vector2 p) {
        Vector2 ab = b - a;
        float lengthSquared = ab.LengthSquared();
        if (lengthSquared < 1e-6f) return (p - a).Length();
        float t = Math.Clamp(Vector2.Dot(p - a, ab)/lengthSquared, 0f, 1f);
        return (p - (a + ab*t)).Length();
    }

    /// <summary>The input socket a link being dragged would connect to right now, if any.</summary>
    private (int node, int port, bool isOutput)? DropTargetAt (
            (int node, int port, bool isOutput)? hoverPort, Vector2 mouse) {
        if (hoverPort is not { } hit || hit.isOutput || hit.node == _dragFromNode) return null;
        foreach ((Rect rect, int node, int port, bool isOutput) in _portRects) {
            if (isOutput || node != hit.node || port != hit.port) continue;
            if (rect.Contains(mouse)) return (node, port, false);
        }
        return null;
    }

    private static void DrawGrid (ImDrawListPtr draw, Vector2 origin, Vector2 size, float zoom) {
        const float baseSpacing = 40f;
        float spacing = baseSpacing*zoom;
        if (spacing < 6f) spacing = baseSpacing;
        uint color = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.045f));
        float offsetX = (_pan.X*zoom) % spacing;
        float offsetY = (_pan.Y*zoom) % spacing;
        if (offsetX < 0f) offsetX += spacing;
        if (offsetY < 0f) offsetY += spacing;
        for (float x = offsetX; x < size.X; x += spacing)
            draw.AddLine(new Vector2(origin.X + x, origin.Y), new Vector2(origin.X + x, origin.Y + size.Y), color);
        for (float y = offsetY; y < size.Y; y += spacing)
            draw.AddLine(new Vector2(origin.X, origin.Y + y), new Vector2(origin.X + size.X, origin.Y + y), color);
    }

    private static void NewGraphInternal () {
        _graph = NewGraph();
        _nextNodeId = 2;
        _selectedNodes.Clear();
        _pan = Vector2.Zero;
        _zoom = 1f;
        _status = "New graph.";
    }

    /// <summary>
    /// Generates the GLSL and writes three files: the fragment source, the graph JSON (for
    /// reopening) and a .shader asset referencing the standard instanced vertex shader.
    /// </summary>
    private static void Save () {
        try {
            Dirs.EnsureExist(Dirs.Shaders);
            string folder = Dirs.ResolveAssetWritePath(_saveFolder);
            Dirs.EnsureExist(folder);
            string safeName = string.Concat(_graph.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "NewGraph";

            string generatedDir = Path.Combine(Dirs.Shaders, "Generated");
            Dirs.EnsureExist(generatedDir);
            string fragmentPath = Path.Combine(generatedDir, safeName + "_Fragment.shader");
            string graphPath = Path.Combine(generatedDir, safeName + ".graph.json");
            string shaderPath = Path.Combine(folder, safeName + ".shader");

            string code = GenerateFragment(_graph);
            File.WriteAllText(fragmentPath, code, new UTF8Encoding(false));
            File.WriteAllText(graphPath, JsonConvert.SerializeObject(_graph, Formatting.Indented), new UTF8Encoding(false));

            string vertexSource = "src/Shaders/Lit_Vertex.shader";
            string fragmentSource = "src/Shaders/Generated/" + safeName + "_Fragment.shader";
            Shader shader = new Shader(vertexSource, fragmentSource, safeName, _graph.Lit);
            try {
                shader.Save(shaderPath);
            } finally {
                shader.Dispose();
            }

            _status = $"Saved {Path.GetRelativePath(Dirs.ProjectRoot, shaderPath)} (+ graph JSON, generated GLSL)";
            Log.log(_status);
        } catch (Exception exception) {
            _status = "Save failed: " + exception.Message;
            Log.log(_status, LogType.error);
        }
    }

    private static void Load (string path) {
        string before = SnapshotGraph();
        try {
            Graph graph = JsonConvert.DeserializeObject<Graph>(File.ReadAllText(path)) ?? NewGraph();
            if (graph.Nodes.Count == 0) graph = NewGraph();
            _graph = graph;
            _nextNodeId = graph.Nodes.Max(node => node.Id) + 1;
            _selectedNodes.Clear();
            _openPath = path;
            _status = "Loaded " + Path.GetFileName(path);
            RecordGraphEdit("shadergraph:load", before);
        } catch (Exception exception) {
            _status = "Open failed: " + exception.Message;
            Log.log(_status, LogType.error);
        }
    }

    /// <summary>Evaluates nodes in dependency order and emits the fragment source.</summary>
    internal static string GenerateFragment (Graph graph) {
        StringBuilder glsl = new();
        glsl.AppendLine("#version 330 core");
        glsl.AppendLine();
        glsl.AppendLine("/// Generated by the Shader Graph tab. Edit the graph, not this file.");
        glsl.AppendLine("#define MAX_SUN_LIGHTS 32");
        glsl.AppendLine("#include \"Common/Noise.glsl\"");
        glsl.AppendLine();
        glsl.AppendLine("in vec3 vNormal;");
        glsl.AppendLine("in vec3 vFragPos;");
        glsl.AppendLine("in vec2 vUV;");
        glsl.AppendLine("in vec3 vViewNormal;");
        glsl.AppendLine();
        glsl.AppendLine("uniform vec3 uViewPos;");
        glsl.AppendLine("uniform float uTime = 0.0;");
        glsl.AppendLine("uniform sampler2D uTexture;");
        glsl.AppendLine();
        if (graph.Lit) {
            glsl.AppendLine("uniform int uSunLightCount = 0;");
            glsl.AppendLine("uniform vec3 uSunLightColor[MAX_SUN_LIGHTS];");
            glsl.AppendLine("uniform float uSunLightIntensity[MAX_SUN_LIGHTS];");
            glsl.AppendLine("uniform vec3 uSunLightDir[MAX_SUN_LIGHTS];");
            glsl.AppendLine("uniform vec3 uAmbientTop = vec3(0.5, 0.7, 1.0);");
            glsl.AppendLine("uniform vec3 uAmbientBottom = vec3(0.15);");
            glsl.AppendLine("uniform float uAmbientIntensity = 1.0;");
            glsl.AppendLine();
        }
        glsl.AppendLine("layout (location = 0) out vec4 FragColor;");
        glsl.AppendLine("layout (location = 1) out vec3 FragNormal;");
        glsl.AppendLine();

        foreach (Node node in graph.Nodes.Where(node => node.Kind == NodeKind.Custom)) {
            glsl.AppendLine($"vec3 custom{node.Id} (vec3 A, vec3 B, vec2 UV, float Time) {{");
            foreach (string line in (node.Text ?? "").Split('\n'))
                glsl.AppendLine("    " + line);
            glsl.AppendLine("}");
            glsl.AppendLine();
        }

        if (graph.Lit) {
            glsl.AppendLine("vec3 Lighting (vec3 N) {");
            glsl.AppendLine("    vec3 ambient = mix(uAmbientBottom, uAmbientTop, N.y*0.5 + 0.5)*uAmbientIntensity;");
            glsl.AppendLine("    vec3 light = vec3(0.0);");
            glsl.AppendLine("    for (int i = 0; i < uSunLightCount; i++) {");
            glsl.AppendLine("        vec3 L = normalize(-uSunLightDir[i]);");
            glsl.AppendLine("        light += uSunLightColor[i]*uSunLightIntensity[i]*max(dot(N, L), 0.0);");
            glsl.AppendLine("    }");
            glsl.AppendLine("    return ambient + light;");
            glsl.AppendLine("}");
            glsl.AppendLine();
        }

        List<Node> order = EvaluationOrder(graph);
        glsl.AppendLine("void main () {");
        foreach (Node node in order) {
            glsl.AppendLine($"    vec3 n{node.Id} = {NodeExpression(graph, node)};");
        }

        Node? output = graph.Nodes.FirstOrDefault(node => node.Kind == NodeKind.Output);
        string color = output is null ? "vec3(0.0)" : InputSource(graph, output.Id, 0) ?? "vec3(0.0)";
        string alpha = output is null || InputSource(graph, output.Id, 1) is null
            ? "1.0" : $"{InputSource(graph, output.Id, 1)}.x";
        if (graph.Lit)
            glsl.AppendLine($"    vec3 lit = {color}*Lighting(normalize(vNormal));");
        else
            glsl.AppendLine($"    vec3 lit = {color};");
        glsl.AppendLine($"    FragColor = vec4(max(lit, vec3(0.0)), clamp({alpha}, 0.0, 1.0));");
        glsl.AppendLine("    FragNormal = normalize(vViewNormal);");
        glsl.AppendLine("}");
        return glsl.ToString();
    }

    private static List<Node> EvaluationOrder (Graph graph) {
        List<Node> order = new();
        HashSet<int> visiting = new();
        HashSet<int> done = new();
        void Visit (Node node) {
            if (!done.Add(node.Id) && !visiting.Contains(node.Id)) return;
            if (visiting.Contains(node.Id)) return; /// cycle: keep declaration order, shader uses previous value
            visiting.Add(node.Id);
            foreach (Link link in graph.Links.Where(link => link.ToNode == node.Id)) {
                Node? source = graph.Nodes.FirstOrDefault(candidate => candidate.Id == link.FromNode);
                if (source is not null) Visit(source);
            }
            visiting.Remove(node.Id);
            order.Add(node);
        }
        foreach (Node node in graph.Nodes) Visit(node);
        return order;
    }

    /// <summary>
    /// The GLSL value arriving on a node input, or null when the socket is unconnected.
    /// Split nodes read the link's source port: output 0/1/2 are the R/G/B channels.
    /// </summary>
    private static string? InputSource (Graph graph, int nodeId, int port) {
        Link? link = graph.Links.LastOrDefault(link => link.ToNode == nodeId && link.ToPort == port);
        if (link is null) return null;
        Node? source = graph.Nodes.FirstOrDefault(node => node.Id == link.FromNode);
        if (source is null) return null;
        if (source.Kind == NodeKind.Split) {
            int channel = Math.Clamp(link.FromPort, 0, 2);
            char channelName = "xyz"[channel];
            return $"vec3(n{source.Id}.{channelName})";
        }
        return $"n{link.FromNode}";
    }

    private static string NodeExpression (Graph graph, Node node) {
        string Input (int port, string fallback) => InputSource(graph, node.Id, port) ?? fallback;
        return node.Kind switch {
            NodeKind.UV => "vec3(vUV, 0.0)",
            NodeKind.Time => "vec3(uTime)",
            NodeKind.Value => $"vec3({node.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)})",
            NodeKind.Color => $"vec3({node.Color.X.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}, " +
                $"{node.Color.Y.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}, " +
                $"{node.Color.Z.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)})",
            NodeKind.Texture => $"texture(uTexture, {Input(0, "vec3(vUV, 0.0)")}.xy).rgb",
            NodeKind.Noise => $"vec3(fbm2({Input(0, "vec3(vUV, 0.0)")}.xy*2.0 + vec2(uTime*0.05), 5)*0.5 + 0.5)",
            NodeKind.Fresnel => $"vec3(pow(1.0 - clamp(dot(normalize(vNormal), normalize(uViewPos - vFragPos)), 0.0, 1.0), " +
                $"{node.Value2.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}))",
            NodeKind.Multiply => $"{Input(0, "vec3(1.0)")}*{Input(1, "vec3(1.0)")}",
            NodeKind.Add => $"{Input(0, "vec3(0.0)")} + {Input(1, "vec3(0.0)")}",
            NodeKind.Lerp => $"mix({Input(0, "vec3(0.0)")}, {Input(1, "vec3(1.0)")}, " +
                $"{Input(2, $"vec3({node.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)})")}.x)",
            /// Split's ports are read by InputSource; the node value itself is unused.
            NodeKind.Split => "vec3(0.0)",
            NodeKind.Combine => $"vec3({Input(0, "vec3(0.0)")}.x, {Input(1, "vec3(0.0)")}.x, {Input(2, "vec3(0.0)")}.x)",
            NodeKind.Custom => $"custom{node.Id}({Input(0, "vec3(0.0)")}, {Input(1, "vec3(1.0)")}, vUV, uTime)",
            NodeKind.Output => "vec3(0.0)",
            _ => "vec3(0.0)",
        };
    }
}
