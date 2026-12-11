using ImGuiNET;

namespace Editor.Graphics;


/// <summary>
/// "Paper" style, dark theme: flat warm-graphite surfaces, light ink text and a single
/// muted terracotta accent. Soft rounding and almost no borders so the UI reads like
/// drawn sheets rather than framed panels.
/// </summary>
/// <remarks>
/// The colors are public mutable statics on purpose: the Editor tab draws this type
/// through <see cref="EditorUI.DrawObject(Type)"/>, so every color is a live color
/// picker. Editing one only changes the stored value — <see cref="SetAccentColor"/>
/// must be rerun afterwards to push it into ImGui's style.
/// </remarks>
public static class EditorUIStyle {

    /// <summary>Accent: muted terracotta, brightened enough to read on graphite.</summary>
    [DrawColor] public static Vector4 AccentColor = new Vector4(0.80f, 1f, 1f, 1);
    /// <summary>Base surface: warm near-black graphite.</summary>
    [DrawColor] public static Vector4 BackgroundColor = new Vector4(0.078f, 0.076f, 0.073f, 1);
    /// <summary>Raised surfaces: headers, buttons, inputs.</summary>
    [DrawColor] public static Vector4 AmbientColor = new Vector4(0.129f, 0.125f, 0.118f, 1);

    [DrawColor] public static Vector4 InkColor = new Vector4(0.880f, 0.865f, 0.835f, 1);
    [DrawColor] public static Vector4 MutedTextColor = new Vector4(0.520f, 0.500f, 0.465f, 1);
    [DrawColor] public static Vector4 LineColor = new Vector4(0.190f, 0.185f, 0.175f, 1);

    /// <summary>Popup surface: one step above the window surface so menus read as flying sheets.</summary>
    [DrawColor] public static Vector4 PopupBackgroundColor = new Vector4(0.135f, 0.131f, 0.123f, 1f);
    /// <summary>Popup edge: brighter than the in-window hairlines, or the menu has no visible frame.</summary>
    [DrawColor] public static Vector4 PopupBorderColor = new Vector4(0.320f, 0.305f, 0.285f, 1f);

    /// <summary>
    /// Gizmo overlay color — the selection outline ring (the only "gizmo" tint that is not an
    /// axis color). Applied to the outline material every frame, so edits show up live.
    /// </summary>
    [DrawColor] public static Vector4 GizmoColor = new Vector4(0f, 1f, 1f, 1f);

    /// <summary>Toolbar buttons: the accent at a few brightnesses, so they read as one family.</summary>
    [Hide] public static Vector4 ToolbarButtonColor => AccentColor * new Vector4(0.34f, 0.34f, 0.34f, 1f);
    [Hide] public static Vector4 ToolbarButtonHovered => AccentColor * new Vector4(0.52f, 0.52f, 0.52f, 1f);
    [Hide] public static Vector4 ToolbarButtonActive => AccentColor * new Vector4(0.70f, 0.70f, 0.70f, 1f);


    public static void SetAccentColor () {
        ImGui.StyleColorsDark();
        ImGuiStylePtr style = ImGui.GetStyle();

        /// Shape — soft corners, hairline borders only where they carry meaning
        style.WindowRounding = 6f;
        style.ChildRounding = 4f;
        style.FrameRounding = 4f;
        style.PopupRounding = 6f;
        style.ScrollbarRounding = 8f;
        style.GrabRounding = 3f;
        style.TabRounding = 4f;
        style.WindowBorderSize = 1f;
        style.ChildBorderSize = 0f;
        style.FrameBorderSize = 0f;
        style.PopupBorderSize = 1f;
        style.TabBorderSize = 0f;

        /// Space
        style.WindowPadding = new Vector2(10f, 8f);
        /// FramePadding.X doubles as the padding around a tree node's unfold arrow, so keep
        /// it tight: wide optional padding makes the tree's left gutter feel empty.
        style.FramePadding = new Vector2(6f, 3f);
        style.ItemSpacing = new Vector2(6f, 4f);
        style.ItemInnerSpacing = new Vector2(6f, 4f);
        style.IndentSpacing = 12f;
        style.ScrollbarSize = 12f;
        style.GrabMinSize = 10f;
        /// Splitter between docked panels: the stock 2 px is a pixel-perfect target. Thicker
        /// separators make every shared edge — including the junctions of four panels — easier
        /// to grab for resizing.
        style.DockingSeparatorSize = 4f;
        style.WindowTitleAlign = new Vector2(0f, 0.5f);
        /// Docked panels have no title bar, so the menu triangle only ever showed up as a
        /// stray mark in the top-left corner of each window. Hiding it also lets the tab
        /// headers start at the window edge.
        style.WindowMenuButtonPosition = ImGuiDir.None;

        /// Text
        style.Colors[(int)ImGuiCol.Text] = InkColor;
        style.Colors[(int)ImGuiCol.TextDisabled] = MutedTextColor;

        /// Surfaces
        style.Colors[(int)ImGuiCol.WindowBg] = BackgroundColor;
        style.Colors[(int)ImGuiCol.ChildBg] = new Vector4(0f, 0f, 0f, 0f); /// children inherit the surface
        style.Colors[(int)ImGuiCol.PopupBg] = PopupBackgroundColor;
        style.Colors[(int)ImGuiCol.MenuBarBg] = AmbientColor;

        style.Colors[(int)ImGuiCol.Border] = LineColor;
        style.Colors[(int)ImGuiCol.BorderShadow] = Vector4.Zero;

        /// Inputs — a touch lighter than the surface so fields still read as editable
        style.Colors[(int)ImGuiCol.FrameBg] = new Vector4(0.165f, 0.160f, 0.152f, 1);
        style.Colors[(int)ImGuiCol.FrameBgHovered] = new Vector4(0.200f, 0.193f, 0.183f, 1);
        style.Colors[(int)ImGuiCol.FrameBgActive] = new Vector4(0.230f, 0.221f, 0.208f, 1);

        /// Titles
        style.Colors[(int)ImGuiCol.TitleBg] = AmbientColor;
        style.Colors[(int)ImGuiCol.TitleBgActive] = new Vector4(0.155f, 0.150f, 0.142f, 1);
        style.Colors[(int)ImGuiCol.TitleBgCollapsed] = BackgroundColor;

        /// Scrollbar
        style.Colors[(int)ImGuiCol.ScrollbarBg] = new Vector4(0f, 0f, 0f, 0f);
        style.Colors[(int)ImGuiCol.ScrollbarGrab] = new Vector4(0.250f, 0.240f, 0.230f, 1);
        style.Colors[(int)ImGuiCol.ScrollbarGrabHovered] = new Vector4(0.310f, 0.300f, 0.285f, 1);
        style.Colors[(int)ImGuiCol.ScrollbarGrabActive] = AccentColor;

        /// Marks
        style.Colors[(int)ImGuiCol.CheckMark] = AccentColor;
        style.Colors[(int)ImGuiCol.SliderGrab] = AccentColor * new Vector4(1, 1, 1, 0.85f);
        style.Colors[(int)ImGuiCol.SliderGrabActive] = AccentColor;

        /// Buttons
        style.Colors[(int)ImGuiCol.Button] = AmbientColor;
        style.Colors[(int)ImGuiCol.ButtonHovered] = new Vector4(0.175f, 0.170f, 0.162f, 1);
        style.Colors[(int)ImGuiCol.ButtonActive] = new Vector4(0.210f, 0.203f, 0.192f, 1);

        /// Selectables / headers — selected rows carry a faint accent wash
        style.Colors[(int)ImGuiCol.Header] = AccentColor * new Vector4(0.45f, 0.45f, 0.45f, 1);
        style.Colors[(int)ImGuiCol.HeaderHovered] = new Vector4(0.180f, 0.175f, 0.166f, 1);
        style.Colors[(int)ImGuiCol.HeaderActive] = AccentColor * new Vector4(0.60f, 0.60f, 0.60f, 1);

        /// Separators
        style.Colors[(int)ImGuiCol.Separator] = LineColor;
        style.Colors[(int)ImGuiCol.SeparatorHovered] = AccentColor * new Vector4(1, 1, 1, 0.7f);
        style.Colors[(int)ImGuiCol.SeparatorActive] = AccentColor;

        style.Colors[(int)ImGuiCol.ResizeGrip] = new Vector4(0f, 0f, 0f, 0f);
        style.Colors[(int)ImGuiCol.ResizeGripHovered] = AccentColor * new Vector4(1, 1, 1, 0.5f);
        style.Colors[(int)ImGuiCol.ResizeGripActive] = AccentColor;

        /// Tabs — the active tab melts into the surface
        style.Colors[(int)ImGuiCol.Tab] = new Vector4(0.115f, 0.111f, 0.105f, 1);
        /// Hover must be clearly brighter than the surface behind it, or the whole header vanishes
        style.Colors[(int)ImGuiCol.TabHovered] = new Vector4(0.300f, 0.262f, 0.238f, 1);
        style.Colors[(int)ImGuiCol.TabActive] = BackgroundColor;
        style.Colors[(int)ImGuiCol.TabUnfocused] = new Vector4(0.100f, 0.097f, 0.092f, 1);
        style.Colors[(int)ImGuiCol.TabUnfocusedActive] = new Vector4(0.135f, 0.130f, 0.124f, 1);

        /// Docking
        style.Colors[(int)ImGuiCol.DockingPreview] = AccentColor * new Vector4(1, 1, 1, 0.45f);
        style.Colors[(int)ImGuiCol.DockingEmptyBg] = BackgroundColor;

        /// Plots
        style.Colors[(int)ImGuiCol.PlotLines] = AccentColor;
        style.Colors[(int)ImGuiCol.PlotLinesHovered] = AccentColor * new Vector4(0.8f, 0.8f, 0.8f, 1);
        style.Colors[(int)ImGuiCol.PlotHistogram] = AccentColor * new Vector4(1, 1, 1, 0.7f);
        style.Colors[(int)ImGuiCol.PlotHistogramHovered] = AccentColor;

        /// Tables
        style.Colors[(int)ImGuiCol.TableHeaderBg] = AmbientColor;
        style.Colors[(int)ImGuiCol.TableBorderStrong] = LineColor;
        style.Colors[(int)ImGuiCol.TableBorderLight] = new Vector4(1f, 1f, 1f, 0.08f);
        style.Colors[(int)ImGuiCol.TableRowBg] = new Vector4(0f, 0f, 0f, 0f);
        style.Colors[(int)ImGuiCol.TableRowBgAlt] = new Vector4(1f, 1f, 1f, 0.025f);

        style.Colors[(int)ImGuiCol.TextSelectedBg] = AccentColor * new Vector4(1, 1, 1, 0.35f);
        style.Colors[(int)ImGuiCol.DragDropTarget] = AccentColor;

        /// No keyboard-navigation outline: it drew a colored rectangle around the last active
        /// widget (tabs, buttons) that read as a "selected" state the editor never intends.
        style.Colors[(int)ImGuiCol.NavHighlight] = new Vector4(0f, 0f, 0f, 0f);
        style.Colors[(int)ImGuiCol.NavWindowingHighlight] = new Vector4(1f, 1f, 1f, 0.7f);
        style.Colors[(int)ImGuiCol.NavWindowingDimBg] = new Vector4(0f, 0f, 0f, 0.25f);
        style.Colors[(int)ImGuiCol.ModalWindowDimBg] = new Vector4(0f, 0f, 0f, 0.5f);
    }

    /// <summary>Style colors that the inspector edits, for cheap change detection.</summary>
    public static Vector4[] SnapshotColors () => [
        AccentColor, BackgroundColor, AmbientColor, InkColor,
        MutedTextColor, LineColor, PopupBackgroundColor, PopupBorderColor, GizmoColor,
    ];

    /// <summary>True when any editable color differs from <paramref name="snapshot"/>.</summary>
    public static bool ColorsChanged (Vector4[] snapshot) {
        Vector4[] current = SnapshotColors();
        if (snapshot.Length != current.Length) return true;
        for (int i = 0; i < current.Length; i++)
            if (snapshot[i] != current[i]) return true;
        return false;
    }

    /// <summary>
    /// The persisted palette. <see cref="EditorPreferences"/> stores one of these in
    /// <c>Data/EditorSettings.json</c>; it is applied on load before
    /// <see cref="SetAccentColor"/> pushes the colors into ImGui.
    /// </summary>
    public class StyleData {
        public Vector4 Accent = AccentColor;
        public Vector4 Background = BackgroundColor;
        public Vector4 Ambient = AmbientColor;
        public Vector4 Ink = InkColor;
        public Vector4 MutedText = MutedTextColor;
        public Vector4 Line = LineColor;
        public Vector4 PopupBackground = PopupBackgroundColor;
        public Vector4 PopupBorder = PopupBorderColor;
        public Vector4 Gizmo = GizmoColor;
    }

    /// <summary>Current palette, for saving.</summary>
    public static StyleData Capture () => new();

    /// <summary>Restores a saved palette. A missing section keeps the built-in defaults.</summary>
    public static void Apply (StyleData? style) {
        if (style is null) return;

        AccentColor = style.Accent;
        BackgroundColor = style.Background;
        AmbientColor = style.Ambient;
        InkColor = style.Ink;
        MutedTextColor = style.MutedText;
        LineColor = style.Line;
        PopupBackgroundColor = style.PopupBackground;
        PopupBorderColor = style.PopupBorder;
        GizmoColor = style.Gizmo;
    }

}
