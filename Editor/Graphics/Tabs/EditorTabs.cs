using System.Reflection;
using System.Linq;
using ImGuiNET;

namespace Editor.Graphics;


public static class EditorTabs {

    //private static List<IInspectorTab> tabs = new List<IInspectorTab>();
    private static Dictionary<string, IEditorTab> tabs = new Dictionary<string, IEditorTab>();
    //public static List<IInspectorTab> Tabs => tabs;

    /// <summary>
    /// Tab visibility lives with the project's data, not next to the build output: the exe
    /// folder changes per configuration and is wiped by a rebuild, so the editor forgot which
    /// tabs were open every time.
    /// </summary>
    private static string TabsFile => Path.Combine(Dirs.Data, "EditorTabs.ini");
    /// <summary>Pre-relocation location, read once so an existing setup is not lost.</summary>
    private static string LegacyTabsFile => Path.Combine(AppContext.BaseDirectory, "EditorTabs.ini");

    /// <summary>
    /// Extra window flags for tab windows this frame. Opening a tab creates a window that
    /// ImGui considers "just activated by the user", so its Begin requests focus; focusing a
    /// window closes every popup that is not its ancestor (<c>ClosePopupsOverWindow</c>),
    /// which collapsed the Tabs menu on the first click. Suppressing the focus request keeps
    /// the menu open for more toggles.
    /// </summary>
    public static ImGuiWindowFlags TabWindowFlags { get; private set; } = ImGuiWindowFlags.None;

    /// <summary>
    /// Tabs toggled on from the Tabs menu, with the frames of focus suppression left. A freshly
    /// docked window only settles its dock node at the end of the frame, so the appearance (and
    /// its focus request) can land on a later frame than the click — a single-frame flag missed
    /// it and the menu still closed. Suppress for a few frames instead.
    /// </summary>
    private static readonly Dictionary<IEditorTab, int> _freshTabs = new();
    private const int freshTabFrames = 3;

    /// <summary>ENGINE_TAB=&lt;name&gt; brings that tab to the front for unattended screenshots.</summary>
    private static readonly string? HarnessTab = Environment.GetEnvironmentVariable("ENGINE_TAB");
    private static int _harnessTabFrames;


    public static void RegisterTabs () {
        IEnumerable<Type> tabTypes = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(x => x.GetTypes())
            .Where(x => typeof(IEditorTab).IsAssignableFrom(x)
                && !x.IsInterface
                && !x.IsAbstract);

        foreach (Type type in tabTypes) {
            if (Activator.CreateInstance(type) is IEditorTab tab)
                RegisterTab(tab);
        }
    }
    public static void RegisterTab (IEditorTab tab) {
        tabs.Add(tab.Name, tab);
    }


    public static void ContextDrawTab () {
        /// Opened from the toolbar, whose style stack has zero window padding; the menu
        /// needs its own padding and frame.
        EditorUI.PushPopupStyle();
        /// Menus normally open at the click position, so the same button dropped a menu at
        /// different spots depending on where it was hit. Anchor it under the Tabs button.
        EditorUI.AlignPopupToOwner("##TabsContext");
        if (!ImGui.BeginPopup("##TabsContext")) {
            EditorUI.PopPopupStyle();
            return;
        }
        EditorUI.AutoClosePopup("##TabsContext");

        /// MenuItemEx's column layout, reproduced: the widest label plus a checkmark
        /// column of 1.2*FontSize. Sizing rows from GetContentRegionAvail() instead made
        /// the popup only as wide as its text, so the tick landed on the last glyph of
        /// the longest label ("Renderer Info").
        float markColumnWidth = MathF.Truncate(ImGui.GetFontSize()*1.2f);
        float labelMaxWidth = 0f;
        foreach (var tabKV in tabs)
            labelMaxWidth = MathF.Max(labelMaxWidth, ImGui.CalcTextSize(tabKV.Value.Name, true).X);
        float rowWidth = labelMaxWidth + ImGui.GetStyle().ItemSpacing.X + markColumnWidth;

        foreach (var tabKV in tabs) {
            IEditorTab tab = tabKV.Value;

            /// Checked rows, like a File/Tools menu (not checkboxes — their squares read as a
            /// settings panel). Selectable with DontClosePopups rather than MenuItem: in ImGui
            /// 1.90 the Selectable underneath MenuItem closes the popup on release, which is
            /// what collapsed this menu after the first toggle no matter how MenuItem was
            /// called. Opening several tabs is one gesture, so the list must stay up.
            /// The explicit size gives the row MenuItem's width, which the tick's right-edge
            /// placement depends on (this binding does not expose SpanAvailWidth).
            Vector2 itemMin = ImGui.GetCursorScreenPos();
            if (ImGui.Selectable(tab.Name, false,
                ImGuiSelectableFlags.DontClosePopups, new Vector2(rowWidth, 0f))) {
                tab.isActive = !tab.isActive;
                /// A freshly opened tab must not steal focus away from this menu; focusing
                /// any window closes the popups it does not contain.
                if (tab.isActive) {
                    TabWindowFlags = ImGuiWindowFlags.NoFocusOnAppearing;
                    _freshTabs[tab] = freshTabFrames;
                }
            }
            if (tab.isActive) DrawCheckMark(itemMin, rowWidth);
        }

        ImGui.EndPopup();
        EditorUI.PopPopupStyle();
    }

    /// <summary>
    /// Menu tick mark, hand-drawn because the row is a Selectable. Placed where ImGui's own
    /// MenuItem drew it before these rows became Selectables: in the mark column at the right
    /// edge of the row, vertically centered by the same fractions MenuItemEx uses. The
    /// geometry is a port of ImGui's RenderCheckMark so it matches the File menu's ticks.
    /// </summary>
    private static void DrawCheckMark (Vector2 itemMin, float rowWidth) {
        float fontSize = ImGui.GetFontSize();
        float size = fontSize*0.866f;
        float thickness = MathF.Max(size/5f, 1f);
        size -= thickness*0.5f;

        /// MenuItemEx: mark box at (OffsetMark + stretch + FontSize*0.40, FontSize*0.134*0.5);
        /// OffsetMark + stretch resolves to the row's right edge minus 0.8*FontSize.
        Vector2 pos = itemMin + new Vector2(
            rowWidth - fontSize*0.8f + thickness*0.25f,
            fontSize*0.134f*0.5f + thickness*0.25f);

        float third = size/3f;
        float bx = pos.X + third;
        float by = pos.Y + size - third*0.5f;
        uint color = ImGui.GetColorU32(ImGuiCol.Text);

        /// RenderCheckMark draws one 3-point polyline; two separate AddLine segments are NOT
        /// identical: each quad ends with a flat cap at the knee, leaving the bottom vertex of
        /// the tick looking cut off. PathStroke joins the segments (miter), like ImGui.
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        drawList.PathLineTo(new Vector2(bx - third, by - third));
        drawList.PathLineTo(new Vector2(bx, by));
        drawList.PathLineTo(new Vector2(bx + third*2f, by - third*2f));
        drawList.PathStroke(color, ImDrawFlags.None, thickness);
    }


    public static void Open (string name) {
        if (tabs.TryGetValue(name, out IEditorTab? tab)) {
            if (!tab.isActive) 
                tab.isActive = true;
        }
    }

    public static void Draw (uint dockspaceId) {
        foreach (var tabKV in tabs) {
            if (tabKV.Value.isActive) {
                IEditorTab tab = tabKV.Value;
                /// Keep the suppression for the first frames after the tab was toggled on; the
                /// dock node can focus the new window a frame or two after its first Begin.
                if (_freshTabs.Count > 0 && _freshTabs.TryGetValue(tab, out int remaining)) {
                    TabWindowFlags = ImGuiWindowFlags.NoFocusOnAppearing;
                    if (--remaining <= 0) _freshTabs.Remove(tab);
                    else _freshTabs[tab] = remaining;
                }
                /// Per tab, not once before the loop: SetNextWindowDockID only applies to the
                /// next Begin, so a single call reaches whichever tab happens to draw first
                /// and every other tab (Game, Prefab...) would open floating.
                ImGui.SetNextWindowDockID(dockspaceId, ImGuiCond.FirstUseEver);
                /// Unattended screenshots capture whichever tab a dock node has in front —
                /// usually the one registered last. ENGINE_TAB=Inspector raises the named tab
                /// for the first frames so a headless run can photograph the pane it means to.
                if (HarnessTab == tab.Name && _harnessTabFrames < 30) {
                    ImGui.SetNextWindowFocus();
                    _harnessTabFrames++;
                }
                tab.Draw();
                TabWindowFlags = ImGuiWindowFlags.None;
            }
        }
    }


    public static void SaveTabs () {
        try {
            /// Dirs.Data may not exist on a brand-new project checkout.
            Directory.CreateDirectory(Dirs.Data);
            using StreamWriter writer = new(TabsFile);

            foreach (var tabKV in tabs) {
                writer.WriteLine($"{tabKV.Key}|{tabKV.Value.isActive}");
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.log($"Could not save tab layout: {ex.Message}", LogType.warning);
        }
    }
    public static void LoadTabs () {
        string file = File.Exists(TabsFile) ? TabsFile
            : File.Exists(LegacyTabsFile) ? LegacyTabsFile
            : TabsFile;
        if (!File.Exists(file)) return;

        foreach (string line in File.ReadAllLines(file)) {
            string[] split = line.Split('|', 2);
            if (split.Length != 2) continue;
            
            if (tabs.TryGetValue(split[0], out IEditorTab? tab) &&
                bool.TryParse(split[1], out bool active)) {
                tab.isActive = active;
            }
        }
    }

    public static void Closing () {
        SaveTabs();
    }

}
