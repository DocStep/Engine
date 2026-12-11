using ImGuiNET;
using Newtonsoft.Json;
using System.Linq;
using System.Text;

namespace Editor.Graphics.Tabs;

/// <summary>
/// Shader Graph: a Unity-style node canvas that generates GLSL. Nodes cover the common
/// building blocks (UV, Time, Value, Color, Texture, Noise, Fresnel, Multiply/Add/Lerp,
/// a free-form Custom Function block) and feed one Output node. Save writes the generated
/// fragment source plus a .shader asset that points at the engine's standard instanced
/// vertex shader, so a graph shader drops onto any MeshComponent exactly like a text shader.
///
/// The graph is intentionally plain data (nodes, links, positions) — no reflection tricks —
/// so the JSON next to the generated source is the editable, diffable source of truth.
/// </summary>
public class ShaderGraphTab : IEditorTab {

    public string Name { get; set; } = "Shader Graph";
    /// On by default so the feature is discoverable; the Tabs menu can hide it again.
    public bool isActive { get; set; } = true;

    public enum NodeKind {
        Output, UV, Time, Value, Color, Texture, Noise, Fresnel, Multiply, Add, Lerp, Custom,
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
            NewGraphInternal();
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120f);
        string graphName = _graph.Name;
        if (ImGui.InputText("Name", ref graphName, 96)) _graph.Name = graphName;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(160f);
        string folder = _saveFolder;
        if (ImGui.InputTextWithHint("Folder", "src/Shaders", ref folder, 256)) _saveFolder = folder;

        ImGui.SameLine();
        bool lit = _graph.Lit;
        if (ImGui.Checkbox("Lit", ref lit)) _graph.Lit = lit;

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

        ImGui.TextDisabled(_status);
        //ImGui.TextDisabled("Click a node to select it. Drag a node by its title bar. Drag from an output dot to an input dot to link. Right-click empty space to add a node. Middle-drag pans.");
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
        NodeKind.Custom => "Custom Function",
        _ => kind.ToString(),
    };

    private static void AddNode (NodeKind kind) {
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
    }

    private void DeleteSelectedNodes () {
        /// The Output node is the graph's root: keep it even when it is part of the selection.
        _graph.Nodes.RemoveAll(node => _selectedNodes.Contains(node.Id) && node.Kind != NodeKind.Output);
        HashSet<int> remaining = _graph.Nodes.Select(node => node.Id).ToHashSet();
        _selectedNodes.RemoveWhere(id => !remaining.Contains(id));
        _graph.Links.RemoveAll(link => !remaining.Contains(link.FromNode) || !remaining.Contains(link.ToNode));
        _status = "Deleted selected nodes.";
    }

    private static bool IsSelected (int id) => _selectedNodes.Contains(id);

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

        /// Pan: middle-drag anywhere on the canvas.
        if (canvasHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Middle)) _panning = true;
        if (_panning) {
            _pan += io.MouseDelta;
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Middle)) _panning = false;
        }

        /// Node rectangles in paint order (last = topmost) and every port hit box, from the
        /// same layout the draw pass uses.
        List<(Rect Rect, int Id)> nodeRects = new(_graph.Nodes.Count);
        _portRects.Clear();
        foreach (Node node in _graph.Nodes) {
            Vector2 min = canvasOrigin + node.Position + _pan;
            nodeRects.Add((new Rect(min, min + NodeSize(node)), node.Id));
            int inputs = InputCount(node.Kind);
            for (int port = 0; port < inputs; port++) {
                Vector2 center = min + new Vector2(0f, 34f + port*24f + 8f);
                _portRects.Add((new Rect(center - new Vector2(7f, 7f), center + new Vector2(7f, 7f)), node.Id, port, false));
            }
            if (HasOutput(node.Kind)) {
                Vector2 center = min + new Vector2(NodeSize(node).X, 34f + 8f);
                _portRects.Add((new Rect(center - new Vector2(7f, 7f), center + new Vector2(7f, 7f)), node.Id, 0, true));
            }
        }

        /// All interaction is resolved before the draw passes, so a dragged node and its links
        /// move in the same frame instead of the curves trailing one frame behind.
        if (canvasHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) {
            (int node, int port, bool isOutput)? portHit = null;
            foreach ((Rect rect, int hitNode, int hitPort, bool isOutput) in _portRects) {
                if (rect.Contains(mouse)) {
                    portHit = (hitNode, hitPort, isOutput);
                    break;
                }
            }

            if (portHit.HasValue && portHit.Value.isOutput) {
                /// Drag from an output dot to an input dot to link.
                _draggingLink = true;
                _dragFromNode = portHit.Value.node;
                _dragFromPort = portHit.Value.port;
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
                    if (portHit is null && IsSelected(hit)) _draggingNodes = true;
                } else if (hitInfo is not null) {
                    /// Body widgets (sliders, colour pickers, text) own their own clicks.
                    if (!IsSelected(hit)) {
                        _selectedNodes.Clear();
                        _selectedNodes.Add(hit);
                    }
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
                Vector2 delta = io.MouseDelta;
                if (delta != Vector2.Zero) {
                    foreach (Node node in _graph.Nodes)
                        if (IsSelected(node.Id)) node.Position += delta;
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
                foreach ((Rect rect, int node, int port, bool isOutput) in _portRects) {
                    if (isOutput || node == _dragFromNode || !rect.Contains(mouse)) continue;
                    _graph.Links.RemoveAll(link => link.ToNode == node && link.ToPort == port);
                    _graph.Links.Add(new Link { FromNode = _dragFromNode, FromPort = _dragFromPort, ToNode = node, ToPort = port });
                    break;
                }
                _draggingLink = false;
            } else if (ImGui.IsKeyPressed(ImGuiKey.Escape)) {
                _draggingLink = false;
            }
        }

        DrawGrid(draw, canvasOrigin, canvasSize);

        /// Background for each node, then widgets on top. Ports are collected first so a link
        /// can be drawn from any output to any input in one pass.
        foreach (Node node in _graph.Nodes) {
            Vector2 nodeMin = canvasOrigin + node.Position + _pan;
            Vector2 nodeSize = NodeSize(node);
            draw.AddRectFilled(nodeMin, nodeMin + nodeSize,
                ImGui.GetColorU32(IsSelected(node.Id) ? ImGuiCol.FrameBgActive : ImGuiCol.FrameBg),
                6f);
            if (IsSelected(node.Id))
                draw.AddRect(nodeMin, nodeMin + nodeSize, ImGui.GetColorU32(EditorUIStyle.AccentColor), 6f, 0, 1.5f);
            draw.AddRectFilled(nodeMin, nodeMin + new Vector2(nodeSize.X, 24f),
                ImGui.GetColorU32(NodeTitleColor(node.Kind)), 6f, ImDrawFlags.RoundCornersTop);
            draw.AddText(nodeMin + new Vector2(8f, 4f), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), node.Kind.ToString());
        }

        DrawLinks(draw, canvasOrigin);

        foreach (Node node in _graph.Nodes)
            DrawNode(node, canvasOrigin);

        /// Pending connection follows the mouse; the offset matches where the output dot is
        /// drawn so the curve starts on the dot and stays attached while the node is dragged.
        if (_draggingLink) {
            Node? dragFrom = _graph.Nodes.FirstOrDefault(n => n.Id == _dragFromNode);
            if (dragFrom is null) {
                _draggingLink = false;
            } else {
                Vector2 from = canvasOrigin + dragFrom.Position + _pan
                    + new Vector2(NodeSize(dragFrom).X, 34f + _dragFromPort*24f + 8f);
                draw.AddBezierCubic(from, from + new Vector2(60f, 0f), mouse - new Vector2(60f, 0f), mouse,
                    ImGui.GetColorU32(EditorUIStyle.AccentColor), 2.5f);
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
                _createNodeAt = ImGui.GetMousePos() - canvasOrigin - _pan;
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
        _ => new Vector4(0.32f, 0.38f, 0.45f, 1f),
    };

    private static int InputCount (NodeKind kind) => kind switch {
        NodeKind.Output => 2,
        NodeKind.Noise or NodeKind.Texture => 1,
        NodeKind.Fresnel => 0,
        NodeKind.Multiply or NodeKind.Add or NodeKind.Custom => 2,
        NodeKind.Lerp => 3,
        _ => 0,
    };

    private static string InputLabel (NodeKind kind, int port) => kind switch {
        NodeKind.Output => port == 0 ? "Color" : "Alpha",
        NodeKind.Noise or NodeKind.Texture => "UV",
        NodeKind.Multiply => port == 0 ? "A" : "B",
        NodeKind.Add => port == 0 ? "A" : "B",
        NodeKind.Lerp => port switch { 0 => "A", 1 => "B", _ => "T" },
        NodeKind.Custom => port == 0 ? "A" : "B",
        _ => "In",
    };

    private static bool HasOutput (NodeKind kind) => true;

    private static Vector2 NodeSize (Node node) {
        float height = 34f + InputCount(node.Kind)*24f + BodyHeight(node) + 12f;
        if (HasOutput(node.Kind)) height = MathF.Max(height, 34f + 24f + 12f);
        float width = node.Kind == NodeKind.Custom ? 220f : 170f;
        return new Vector2(width, height);
    }

    private static float BodyHeight (Node node) => node.Kind switch {
        NodeKind.Value or NodeKind.Color or NodeKind.Custom or NodeKind.Fresnel or NodeKind.Lerp => 30f,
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
        Vector2 min = canvasOrigin + node.Position + _pan
            + new Vector2(8f, 34f + InputCount(node.Kind)*24f);
        Vector2 max = min + new Vector2(NodeSize(node).X - 16f, height);
        return new Rect(min - new Vector2(2f, 2f), max + new Vector2(2f, 2f)).Contains(point);
    }

    private void DrawNode (Node node, Vector2 canvasOrigin) {
        Vector2 nodeMin = canvasOrigin + node.Position + _pan;
        Vector2 size = NodeSize(node);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        int inputs = InputCount(node.Kind);
        for (int port = 0; port < inputs; port++) {
            Vector2 center = nodeMin + new Vector2(0f, 34f + port*24f + 8f);
            draw.AddCircleFilled(center, 5f, ImGui.GetColorU32(ImGuiCol.ButtonActive));
            draw.AddText(center + new Vector2(10f, -ImGui.GetTextLineHeight()*0.5f),
                ImGui.GetColorU32(ImGuiCol.Text), InputLabel(node.Kind, port));
        }

        if (HasOutput(node.Kind)) {
            Vector2 center = nodeMin + new Vector2(size.X, 34f + 8f);
            draw.AddCircleFilled(center, 5f, ImGui.GetColorU32(new Vector4(0.45f, 0.85f, 0.55f, 1f)));
        }

        /// Body widgets, positioned inside the node. They are real ImGui items so typing and
        /// colour picking feel native.
        float bodyTop = nodeMin.Y + 34f + inputs*24f;
        float bodyLeft = nodeMin.X + 8f;
        float bodyWidth = size.X - 16f;
        ImGui.PushID($"nodeBody{node.Id}");
        switch (node.Kind) {
            case NodeKind.Value: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                float value = node.Value;
                if (ImGui.DragFloat("##value", ref value, 0.01f)) node.Value = value;
                break;
            }
            case NodeKind.Color: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                Vector3 color = node.Color;
                if (ImGui.ColorEdit3("##color", ref color)) node.Color = color;
                break;
            }
            case NodeKind.Fresnel: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                float power = node.Value2;
                if (ImGui.DragFloat("##power", ref power, 0.05f, 0.25f, 16f)) node.Value2 = power;
                break;
            }
            case NodeKind.Lerp: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                ImGui.SetNextItemWidth(bodyWidth);
                float blend = node.Value;
                if (ImGui.DragFloat("##blend", ref blend, 0.01f, 0f, 1f)) node.Value = blend;
                break;
            }
            case NodeKind.Custom: {
                ImGui.SetCursorScreenPos(new Vector2(bodyLeft, bodyTop));
                string text = node.Text;
                if (ImGui.InputTextMultiline("##body", ref text, 2048, new Vector2(bodyWidth, 64f)))
                    node.Text = text;
                break;
            }
        }
        ImGui.PopID();
    }

    private void DrawLinks (ImDrawListPtr draw, Vector2 canvasOrigin) {
        foreach (Link link in _graph.Links) {
            Node? from = _graph.Nodes.FirstOrDefault(node => node.Id == link.FromNode);
            Node? to = _graph.Nodes.FirstOrDefault(node => node.Id == link.ToNode);
            if (from is null || to is null) continue;
            Vector2 start = canvasOrigin + from.Position + _pan
                + new Vector2(NodeSize(from).X, 34f + link.FromPort*24f + 8f);
            Vector2 end = canvasOrigin + to.Position + _pan + new Vector2(0f, 34f + link.ToPort*24f + 8f);
            draw.AddBezierCubic(start, start + new Vector2(70f, 0f), end - new Vector2(70f, 0f), end,
                ImGui.GetColorU32(new Vector4(0.65f, 0.70f, 0.78f, 0.9f)), 2.2f);
        }
    }

    private static void DrawGrid (ImDrawListPtr draw, Vector2 origin, Vector2 size) {
        const float spacing = 40f;
        uint color = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.045f));
        float offsetX = _pan.X % spacing;
        float offsetY = _pan.Y % spacing;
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
        try {
            Graph graph = JsonConvert.DeserializeObject<Graph>(File.ReadAllText(path)) ?? NewGraph();
            if (graph.Nodes.Count == 0) graph = NewGraph();
            _graph = graph;
            _nextNodeId = graph.Nodes.Max(node => node.Id) + 1;
            _selectedNodes.Clear();
            _openPath = path;
            _status = "Loaded " + Path.GetFileName(path);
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

    private static string? InputSource (Graph graph, int nodeId, int port) {
        Link? link = graph.Links.LastOrDefault(link => link.ToNode == nodeId && link.ToPort == port);
        if (link is null) return null;
        if (graph.Nodes.All(node => node.Id != link.FromNode)) return null;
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
            NodeKind.Custom => $"custom{node.Id}({Input(0, "vec3(0.0)")}, {Input(1, "vec3(1.0)")}, vUV, uTime)",
            NodeKind.Output => "vec3(0.0)",
            _ => "vec3(0.0)",
        };
    }
}
