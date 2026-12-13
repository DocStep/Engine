using System;
using System.Numerics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Marshal = System.Runtime.InteropServices.Marshal;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using ImGuiNET;
using Engine;
using Editor;
using Engine.Graphics;
using Engine.Input;

namespace Editor.Graphics;


public class EditorUI : Singleton<EditorUI>, IDisposable {

    protected override void Init () {
        if (Renderer.GL.RawGL is null) {
            Log.log("[Vulkan] the editor UI (ImGui) is OpenGL-only; running this launch without editor windows", LogType.warning);
            return;
        }
        ImGUI = new ImGuiController(Renderer.GL.RawGL, Windows.Window, Windows.Input);

        SetDock();
        /// Preferences first: they carry the saved palette, which must be in place before
        /// the style is pushed into ImGui.
        EditorPreferences.Load();
        EditorUIStyle.SetAccentColor();
        //SetFont(AssetsEngine._fontData);

        /// Window layout is project data too: the default ini name resolves next to the
        /// exe, which changes per configuration and is wiped on rebuild. Null the name so
        /// ImGui never writes there, and load/save Data/imgui.ini explicitly below.
        unsafe { ImGui.GetIO().NativePtr->IniFilename = null; }
        ImGui.LoadIniSettingsFromDisk(ExistingImGuiIniFile ?? ImGuiIniFile);

        EditorTabs.RegisterTabs();
        EditorTabs.LoadTabs();

        Inputs.de_UpdateInput += UpdateInput;

        Engine.Engine.Instance.de_UpdateAlways += Update;
        Engine.Engine.Instance.de_Render += Draw;
        Engine.Engine.Instance.de_ClosingRequest += OnClosingRequest;
        Engine.Engine.Instance.de_NavBackRequest += OnNavBackRequest;
        Engine.Engine.Instance.de_Closing += EditorTabs.Closing;
        /// Prepended, not appended: the renderer disposes itself from this same event and
        /// that tears the ImGui context down, after which serializing the layout crashes.
        Engine.Engine.Instance.de_Closing = SaveIni + Engine.Engine.Instance.de_Closing;

        Renderer.Instance.de_Dispose += Dispose;
        new CameraEditor();

        //Draw();

        //ComponentManager.Instance.de_RegisterType += RegisterType;
        RegisterTypes();

        EditorShortcuts.Load();
        EditorPreferences.ApplyRendering();
        ApplyPreferredFont();
    }

    /// <summary>ImGui docking layout, stored with the project rather than the build output.</summary>
    private static string ImGuiIniFile => Path.Combine(Dirs.Data, "imgui.ini");

    /// <summary>
    /// Existing layout to seed from on first run: older builds wrote imgui.ini next to the
    /// working directory (repo root or the project folder), so a fresh Data/ copy would
    /// otherwise start with a blank docking layout.
    /// </summary>
    private static string? ExistingImGuiIniFile {
        get {
            foreach (string candidate in new[] {
                ImGuiIniFile,
                Path.Combine(Directory.GetCurrentDirectory(), "imgui.ini"),
                Path.Combine(AppContext.BaseDirectory, "imgui.ini"),
            }) {
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }

    /// <summary>
    /// ImGui asks for an ini write through <see cref="ImGuiIOPtr.WantSaveIniSettings"/> when
    /// a layout change settles; with no ini filename set it never saves on its own, so the
    /// closing hook flushes any change made in the last seconds.
    /// </summary>
    private static void SaveIni () {
        try {
            Directory.CreateDirectory(Dirs.Data);
            /// Serialize in memory and write from managed code: ImGui's own
            /// SaveIniSettingsToDisk crashed when called from the window-closing event.
            File.WriteAllText(ImGuiIniFile, ImGui.SaveIniSettingsToMemory());
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.log($"Could not save editor layout: {ex.Message}", LogType.warning);
        }
    }

    public ImGuiController ImGUI = null!;

    private static readonly Dictionary<Type, Action<Component>> _drawers = new Dictionary<Type, Action<Component>>();

    private static readonly HashSet<object> _visiting = new HashSet<object>(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Reflection metadata, resolved once per type/member. The inspector runs on every frame
    /// while a tab is open, and <c>GetMembers</c> + LINQ + <c>GetCustomAttributes</c> per node
    /// per frame is what made the Graphics tab crawl: a handful of objects are cheap, a graph
    /// that reaches the renderer internals is not.
    /// </summary>
    private static readonly Dictionary<Type, MemberInfo[]> _membersCache = new();
    private static readonly Dictionary<Type, MemberInfo[]> _staticMembersCache = new();
    private static readonly Dictionary<MemberInfo, Attribute[]> _attributesCache = new();
    private static int _depth = 0;
    private const int maxDepth = 32;

    /// <summary>Per-frame cap on reflected nodes so a pathological object graph cannot stall the editor.</summary>
    private static int _nodeBudget = maxNodesPerFrame;
    private const int maxNodesPerFrame = 20000;
    private static bool _budgetWarned;

    /// <summary>Slider that is currently swapped for a text field so an exact value can be typed.</summary>
    private static string? _sliderEditLabel;
    private static float _sliderEditValue;
    private static bool _sliderEditFocus;

    public bool isUIClick { get; private set; } = false;
    private bool _docked = false;
    //private bool _dockBuilt = false;
    private bool _isClosing = false;
    private bool _closeConfirmationRequested;
    private bool _closeConfirmed;
    private bool _closeRequested;
    private string? _saveError;

    public const bool drawInverted = true;
    public const float valueStep = 0.01f;

    /// inspector row layout — Unity-style margin instead of an ImGui table
    private const float labelRatio = 0.5f;
    private const float minLabelWidth = 100f;
    /// Recalculated each frame from the interface font so a large font is not clipped.
    private float _toolbarHeight = 24f;


    private Vector2 sceneAvail = new Vector2(1280, 720);
    public Vector2 SceneAvail => sceneAvail;

    public Vector2 _sceneRectMin { get; private set; }
    public Vector2 _sceneRectMax { get; private set; }
    public void UpdateSceneRect (Vector2 min, Vector2 max) {
        _sceneRectMin = min;
        _sceneRectMax = max;
    }

    public bool isSceneUIHovered { get; private set; }
    public void UpdateUIHovered (bool isHovered) {
        isSceneUIHovered = isHovered;
    }
    public bool isMouseHooked () {
        Vector2 availSize = ImGui.GetContentRegionAvail();
        Vector2 elementPos = ImGui.GetCursorScreenPos();
        return true;
    }


    public void Update () {
        if (_isClosing) return;

        /// Font atlas rebuilds must happen between frames, never inside one
        ApplyPendingFont();
        EnsureResizeBackendFlags();

        ImGUI.Update((float)Time.unscaledDeltaTime);

        /// The pointer may be resting over another application on top of this window. GLFW
        /// then sends no mouse events, and the position the backend keeps feeding ImGui is
        /// stale — the editor would go on highlighting and reacting to whatever sat under
        /// the pointer last. Moving ImGui's pointer off-screen drops every hover state.
        if (!WinLib.IsCursorOverWindow(Windows.Window)) {
            ImGuiIOPtr io = ImGui.GetIO();
            io.MousePos = new Vector2(-float.MaxValue, -float.MaxValue);
            for (int button = 0; button < 5; button++) io.MouseDown[button] = false;
            io.MouseWheel = 0f;
            io.MouseWheelH = 0f;
        }

        EditorShortcuts.Update();
        ApplyHarnessSelection();
        ApplyHarnessReveal();

        bool wantCapture = ImGui.GetIO().WantCaptureMouse || ImGui.IsAnyItemActive();
        isUIClick = wantCapture && !isSceneUIHovered;

        /// Editor and game share the same input streams. Focus follows the click, like
        /// Unity: the Game view owns the game's input until Escape releases it, and a
        /// visible pointer — or any scene-view navigation — means the editor owns input,
        /// so editing never reaches the running game. Clicking the Game view hands input
        /// back. The viewport and gizmos read the raw pointer (Inputs.RawPressed*), which
        /// the block below does not clear.
        if (Engine.Engine.Instance.EngineState != EngineStates.Ready
            || Inputs.Actions[Inputs.NavBack].pressedDown
            || Inputs.Actions[Inputs.Exit].pressedDown)
            isGameFocused = false;

        /// Using the Scene view while playing hands input back to the editor. Without this
        /// the game stayed focused (and the editor camera frozen) after one click on the
        /// Game view, until Escape — there was no way back to scene navigation mid-play.
        if (isGameFocused && Engine.Engine.Instance.EngineState == EngineStates.Ready
            && isSceneUIHovered && Inputs.isMouseVisible)
            isGameFocused = false;

        Inputs.isGameplayBlocked = Engine.Engine.Instance.IsEditor
            && (!isGameFocused || Inputs.isMouseVisible);

        /// A press-and-drag may lock the pointer in raw mode so the OS cursor cannot leave
        /// the window, but once every button is up the pointer must come back — even when
        /// the release happened over a panel, outside the scene view, or outside the window
        /// (the up-event then never reaches the scene). Leaving it hidden made a plain
        /// click-and-move look like the cursor vanished. The game's own lock is exempt: while
        /// it owns input the pointer stays captured (Escape hands it back).
        if (!isGameFocused && !Inputs.isMouseVisible && Windows.Input?.Mice is { Count: > 0 } mice) {
            if (!mice[0].IsButtonPressed(Silk.NET.Input.MouseButton.Left)
                && !mice[0].IsButtonPressed(Silk.NET.Input.MouseButton.Right)
                && !mice[0].IsButtonPressed(Silk.NET.Input.MouseButton.Middle))
                Inputs.MouseShow();
        }
    }

    /// <summary>
    /// True while the Game view owns the game's input (its pointer capture). Set when the
    /// Game view is clicked, cleared by Escape or by leaving play. Gameplay input is
    /// neutralized whenever this is false, even if the camera hid the pointer for a drag.
    /// </summary>
    public static bool isGameFocused { get; private set; }
    public static void SetGameplayFocus (bool focused) => isGameFocused = focused;

    /// <summary>
    /// Unattended screenshot hook: ENGINE_SELECT=objectname selects that object once the
    /// scene exists, so the selection outline and gizmo can be verified without a mouse.
    /// </summary>
    private static bool _harnessSelectDone;
    private static void ApplyHarnessSelection () {
        if (_harnessSelectDone) return;
        string? name = Environment.GetEnvironmentVariable("ENGINE_SELECT");
        if (string.IsNullOrWhiteSpace(name)) {
            _harnessSelectDone = true;
            return;
        }
        Scene? scene = SceneManager.ActiveScene;
        if (scene is null) return;
        GameObject? go = scene.Find(name);
        if (go is null) return;
        Gizmos._gizmo_Selected.UpdateSelected(go, fromSceneClick: true);
        /// The editor scene view has to be the visible tab: the Game tab renders the game
        /// camera through its own stack and never draws gizmos, so opening it would hide
        /// the very selection handle this hook exists to verify.
        EditorTabs.Open("Scene");
        _harnessSelectDone = true;
    }

    /// <summary>Unattended reveal hook: ENGINE_REVEAL=src/Materials/Bush.mat opens the
    /// Explorer on that asset, so headless screenshots can check the reveal path.</summary>
    private static bool _harnessRevealDone;
    private static void ApplyHarnessReveal () {
        if (_harnessRevealDone) return;
        string? path = Environment.GetEnvironmentVariable("ENGINE_REVEAL");
        if (string.IsNullOrWhiteSpace(path)) {
            _harnessRevealDone = true;
            return;
        }
        _harnessRevealDone = true;
        ExplorerTab.RevealAsset(path);
    }

    /// <summary>Asset file selected in the Explorer. The Inspector shows its editable values
    /// instead of the scene selection; selecting an object in the scene clears it.</summary>
    public static string? selectedAssetPath;
    public static void SelectAsset (string? path) => selectedAssetPath = path;

    /// <summary>Snapshot of the popup owner's rect (the toolbar button that opened it).</summary>
    private static Vector2 _popupOwnerMin = new Vector2(-1f);
    private static Vector2 _popupOwnerMax = new Vector2(-1f);
    private static string? _popupOwnerId;



    /// <summary>
    /// ImGui requires the backend to claim cursor support for window resizing from edges.
    /// Silk's controller never sets the flag, so ImGui's sanity check force-disables
    /// <c>ConfigWindowsResizeFromEdges</c> on first frame, leaving only the bottom-right
    /// grip. The flag only gates cursor feedback, which <see cref="ApplyMouseCursor"/>
    /// provides, so claim it and make sure edge/corner resizing stays enabled.
    /// </summary>
    private static void EnsureResizeBackendFlags () {
        ImGuiIOPtr io = ImGui.GetIO();
        io.BackendFlags |= ImGuiBackendFlags.HasMouseCursors;
        io.ConfigWindowsResizeFromEdges = true;
    }

    /// <summary>Last shape handed to the OS pointer, so it is only touched on change.</summary>
    private static Silk.NET.Input.StandardCursor _mouseCursorShape = Silk.NET.Input.StandardCursor.Arrow;

    /// <summary>Maps ImGui's requested pointer onto the OS cursor (edge/corner feedback).</summary>
    private static void ApplyMouseCursor () {
        Silk.NET.Input.StandardCursor wanted = ImGui.GetMouseCursor() switch {
            ImGuiMouseCursor.TextInput => Silk.NET.Input.StandardCursor.IBeam,
            ImGuiMouseCursor.ResizeNS => Silk.NET.Input.StandardCursor.VResize,
            ImGuiMouseCursor.ResizeEW => Silk.NET.Input.StandardCursor.HResize,
            ImGuiMouseCursor.ResizeNESW => Silk.NET.Input.StandardCursor.NeswResize,
            ImGuiMouseCursor.ResizeNWSE => Silk.NET.Input.StandardCursor.NwseResize,
            ImGuiMouseCursor.ResizeAll => Silk.NET.Input.StandardCursor.ResizeAll,
            ImGuiMouseCursor.Hand => Silk.NET.Input.StandardCursor.Hand,
            ImGuiMouseCursor.NotAllowed => Silk.NET.Input.StandardCursor.NotAllowed,
            _ => Silk.NET.Input.StandardCursor.Arrow,
        };
        if (wanted == _mouseCursorShape) return;
        _mouseCursorShape = wanted;

        if (Windows.Input is null || Windows.Input.Mice.Count == 0) return;

        Silk.NET.Input.ICursor cursor = Windows.Input.Mice[0].Cursor;
        cursor.Type = Silk.NET.Input.CursorType.Standard;
        cursor.StandardCursor = wanted;
    }

    public void Draw () {
        if (_isClosing) return;

        _depth = 0;
        _nodeBudget = maxNodesPerFrame;
        _budgetWarned = false;
        _visiting.Clear();

        /// The toolbar is sized by the buttons it holds, which are sized by the font.
        _toolbarHeight = MathF.Ceiling(ImGui.GetFrameHeight()) + 2f;

        /// Switch to the real backbuffer for ImGui — dockspace, panels, and the Scene image itself
        Renderer.GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        Renderer.GL.DrawBuffer(GLEnum.Back);
        Renderer.GL.Viewport(0, 0, (uint)Renderer.Instance.Stats.WindowSize.X, (uint)Renderer.Instance.Stats.WindowSize.Y);
        Renderer.GL.ClearColor(Constants.clearColor.X, Constants.clearColor.Y, Constants.clearColor.Z, 1f);
        Renderer.GL.Clear(ClearBufferMask.ColorBufferBit);

        DrawToolbar();
        DrawCloseConfirmation();
        DrawSceneChangeConfirmation();
        DrawSaveError();
        ScriptCreator.Draw();
        DrawShortcutsWindow();

        uint dockspaceId = ImGui.GetID("MainDockspace");
        DrawDockHost(dockspaceId);

        /// EditorTabs.Draw docks each tab itself — a single SetNextWindowDockID here
        /// would only reach the first window submitted afterwards.
        EditorTabs.Draw(dockspaceId);

        /// Toasts sit above the docked panels, so they are submitted after them.
        EditorToast.Draw();

        /// ImGui resolves the wanted pointer only after all widgets are submitted.
        ApplyMouseCursor();

        //ImGui.ShowMetricsWindow();

        ImGUI.Render();

        ImGuiIOPtr io = ImGui.GetIO();
        if (io.WantSaveIniSettings) {
            SaveIni();
            io.WantSaveIniSettings = false;
        }

        _docked = true;
        if (_closeRequested) Windows.Window.Close();
    }


    private void DrawToolbar () {
        ImGuiViewportPtr viewport = ImGui.GetMainViewport();

        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(new Vector2(viewport.Size.X, _toolbarHeight));
        ImGui.SetNextWindowSizeConstraints(
            new Vector2(viewport.Size.X, _toolbarHeight),
            new Vector2(viewport.Size.X, _toolbarHeight)
        );
        ImGui.SetNextWindowViewport(viewport.ID);

        ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.AlwaysAutoResize;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(4, 0));
        //ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4, 0));
        //ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);

        ImGui.Begin("##Toolbar", flags);
        PushToolbarButtonStyle();

        /// Undo / redo lead the bar, Unity-style.
        ImGui.BeginDisabled(!EditorHistory.CanUndo);
        if (ImGui.Button("<##Undo"))
            EditorHistory.Undo();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Undo (Ctrl+Z)");
        ImGui.SameLine(0f, 2f);
        ImGui.BeginDisabled(!EditorHistory.CanRedo);
        if (ImGui.Button(">##Redo"))
            EditorHistory.Redo();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Redo (Ctrl+Y)");
        ImGui.SameLine();

        if (ImGui.Button("File")) {
            OpenToolbarPopup("##FileMenu");
        }
        DrawFileMenu();

        ImGui.SameLine();
        if (ImGui.Button("Tabs")) {
            OpenToolbarPopup("##TabsContext");
        }
        EditorTabs.ContextDrawTab();

        ImGui.SameLine();
        if (ImGui.Button("Tools")) {
            OpenToolbarPopup("##ToolMenu");
        }
        DrawToolMenu();

        bool isPlaying = Engine.Engine.Instance.EngineState == EngineStates.Ready;
        string playLabel = isPlaying ? "Pause" : "Play";

        ImGui.SameLine();
        float playButtonWidth = ImGui.CalcTextSize(playLabel).X + ImGui.GetStyle().FramePadding.X*2f;
        ImGui.SetCursorPosX((viewport.Size.X - playButtonWidth)*0.5f);
        if (ImGui.Button(playLabel))
            Engine.Engine.Instance.EngineState = isPlaying ? EngineStates.Paused : EngineStates.Ready;

        PopToolbarButtonStyle();

        ImGui.SetCursorPosX(viewport.Size.X - ImGui.GetStyle().WindowPadding.X - 1f);
        ImGui.Dummy(new Vector2(1f, 1f));

        ImGui.End();
        ImGui.PopStyleVar(1);
    }

    /// <summary>Every toolbar button shares the accent, so the bar reads as one control strip.</summary>
    private static void PushToolbarButtonStyle () {
        ImGui.PushStyleColor(ImGuiCol.Button, EditorUIStyle.ToolbarButtonColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, EditorUIStyle.ToolbarButtonHovered);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, EditorUIStyle.ToolbarButtonActive);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorUIStyle.InkColor);
    }
    private static void PopToolbarButtonStyle () => ImGui.PopStyleColor(4);

    /// <summary>
    /// Popup/menu styling. Must be pushed before <c>BeginPopup*</c> and popped after
    /// <c>EndPopup</c> (also on the not-open path): popups inherit the current style
    /// stack, and the toolbar's zero-vertical WindowPadding was making every menu row
    /// sit edge to edge with no frame. Menus also get an explicit brighter border and
    /// surface so they read as their own layer over the dark panels.
    /// </summary>
    public static void PushPopupStyle () {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(7f, 6f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 4f));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f, 3f));
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, EditorUIStyle.PopupBackgroundColor);
        ImGui.PushStyleColor(ImGuiCol.Border, EditorUIStyle.PopupBorderColor);
    }
    public static void PopPopupStyle () {
        ImGui.PopStyleColor(2);
        ImGui.PopStyleVar(4);
    }

    /// <summary>
    /// Opens a toolbar popup and remembers the button that owns it. Menus drop down
    /// below the bar, so the pointer resting on the button is already "outside" —
    /// without the owner rect the popup closed after the auto-close delay while the
    /// pointer had not moved, and a second click reopened it only to close again.
    /// </summary>
    private static void OpenToolbarPopup (string id) {
        ImGui.OpenPopup(id);
        _popupOwnerMin = ImGui.GetItemRectMin();
        _popupOwnerMax = ImGui.GetItemRectMax();
        _popupOwnerId = id;
    }

    /// <summary>
    /// Pins a toolbar popup under the button that opened it. ImGui opens popups at the
    /// click position, so the same button dropped its menu at a different offset depending
    /// on where inside it was hit. Call before BeginPopup.
    /// </summary>
    public static void AlignPopupToOwner (string id) {
        if (_popupOwnerId != id) return;
        ImGui.SetNextWindowPos(new Vector2(_popupOwnerMin.X, _popupOwnerMax.Y));
    }

    private void DrawFileMenu () {
        PushPopupStyle();
        if (!ImGui.BeginPopup("##FileMenu")) {
            PopPopupStyle();
            return;
        }
        AutoClosePopup("##FileMenu");

        if (ImGui.MenuItem("Save Scene", "Ctrl+S")) SaveScene();
        ImGui.Separator();
        if (ImGui.MenuItem("Exit")) Windows.Window.Close();

        ImGui.EndPopup();
        PopPopupStyle();
    }

    private static void DrawToolMenu () {
        PushPopupStyle();
        if (!ImGui.BeginPopup("##ToolMenu")) {
            PopPopupStyle();
            return;
        }
        AutoClosePopup("##ToolMenu");

        /// Intentionally empty for now — the menu exists so tools have a home later.
        if (ImGui.MenuItem("Shortcuts..."))
            _showShortcuts = true;

        ImGui.EndPopup();
        PopPopupStyle();
    }

    /// <summary>How long the pointer may stay outside a menu before it closes itself.</summary>
    private const double popupAutoCloseDelay = 0.2d;
    private static double _popupHoverLeftAt = -1d;
    /// <summary>The pointer may sit this far outside a popup edge and still count as inside.</summary>
    private const float popupHoverMargin = 4f;

    /// <summary>
    /// Dismisses the current popup once the pointer has been outside it for a moment.
    /// ImGui menus otherwise stay open until something is clicked. Child popups count as
    /// part of the parent, so opening "Create > Mesh" does not close "Create" first.
    /// Call right after BeginPopup and before EndPopup.
    /// </summary>
    public static void AutoClosePopup (string? ownerPopup = null) {
        /// A popup is placed under the pointer when it opens, but ImGui only resolves the
        /// hovered window on a later frame. Starting (or inheriting) a countdown on that
        /// frame made a menu that was just clicked open look abandoned and close itself.
        if (ImGui.IsWindowAppearing()) {
            _popupHoverLeftAt = -1d;
            return;
        }

        if (IsPopupHovered(ownerPopup)) {
            _popupHoverLeftAt = -1d;
            return;
        }

        double now = ImGui.GetTime();
        if (_popupHoverLeftAt < 0d) {
            _popupHoverLeftAt = now;
            return;
        }
        if (popupAutoCloseDelay <= now - _popupHoverLeftAt) {
            _popupHoverLeftAt = -1d;
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary>The pointer is over this popup, one of its child menus, or its toolbar button.</summary>
    private static bool IsPopupHovered (string? ownerPopup) {
        /// IsWindowHovered reports false while an item is being dragged and lags a frame
        /// behind a popup that just appeared, so the popup rectangle is checked as well.
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            return true;

        Vector2 mouse = ImGui.GetIO().MousePos;
        Vector2 min = ImGui.GetWindowPos();
        Vector2 max = min + ImGui.GetWindowSize();
        if (min.X - popupHoverMargin <= mouse.X && mouse.X <= max.X + popupHoverMargin
            && min.Y - popupHoverMargin <= mouse.Y && mouse.Y <= max.Y + popupHoverMargin)
            return true;

        /// The owning toolbar button counts as part of the menu: the pointer has to pass
        /// over it to reach the menu and may rest there while the menu is open.
        if (ownerPopup is not null && ownerPopup == _popupOwnerId)
            return _popupOwnerMin.X - popupHoverMargin <= mouse.X && mouse.X <= _popupOwnerMax.X + popupHoverMargin
                && _popupOwnerMin.Y - popupHoverMargin <= mouse.Y && mouse.Y <= _popupOwnerMax.Y + popupHoverMargin;

        return false;
    }

    private bool OnClosingRequest () {
        if (_closeConfirmed) return true;
        if (SceneManager.ActiveScene?.HasUnsavedChanges != true) return true;

        _closeConfirmationRequested = true;
        return false;
    }
    private bool OnNavBackRequest () {
        /// Escape never closes the editor on its own, and it only prompts when there are
        /// actually unsaved changes — a freshly loaded scene is clean, so nothing pops up.
        if (!_closeConfirmed && SceneManager.ActiveScene?.HasUnsavedChanges == true)
            _closeConfirmationRequested = true;
        return false;
    }
    private void DrawCloseConfirmation () {
        if (_closeConfirmationRequested) {
            if (Inputs.Actions[Inputs.NavBack].pressed) return;
            ImGui.OpenPopup("Unsaved Scene Changes");
            _closeConfirmationRequested = false;
        }
        if (!ImGui.BeginPopupModal("Unsaved Scene Changes", ImGuiWindowFlags.AlwaysAutoResize)) return;

        ImGui.TextWrapped(SceneManager.ActiveScene?.HasUnsavedChanges == true
            ? "The scene has unsaved changes. Save before closing?"
            : "Save the scene before closing?");
        if (_saveError is not null) ImGui.TextWrapped(_saveError);

        /// Dialog keys, like every other editor modal: Escape cancels, Enter confirms the
        /// safe path (save, then act).
        bool cancel = ImGui.IsKeyPressed(ImGuiKey.Escape);
        bool confirm = ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter);

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.12f, 0.48f, 0.18f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.16f, 0.62f, 0.24f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.08f, 0.36f, 0.12f, 1f));
        if (ImGui.Button("Save and Close") || confirm) {
            if (SaveScene()) {
                _closeConfirmed = true;
                _closeRequested = true;
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.PopStyleColor(3);
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.55f, 0.12f, 0.12f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.72f, 0.18f, 0.18f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.42f, 0.08f, 0.08f, 1f));
        if (ImGui.Button("Close Without Saving")) {
            _closeConfirmed = true;
            _closeRequested = true;
            ImGui.CloseCurrentPopup();
        }
        ImGui.PopStyleColor(3);
        ImGui.SameLine();
        if (ImGui.Button("Cancel") || cancel) {
            _saveError = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }
    private void DrawSaveError () {
        if (_saveError is null || ImGui.IsPopupOpen("Unsaved Scene Changes")) return;
        ImGui.OpenPopup("Scene Save Error");
        if (!ImGui.BeginPopupModal("Scene Save Error", ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextWrapped(_saveError);
        bool confirm = ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter);
        bool cancel = ImGui.IsKeyPressed(ImGuiKey.Escape);
        if (ImGui.Button("OK") || confirm || cancel) {
            _saveError = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }
    /// <summary>Scene switch waiting for the unsaved-changes prompt.</summary>
    private static Action? _pendingSceneChange;
    private static bool _sceneChangeRequested;

    /// <summary>
    /// Runs a scene-replacing action (open a scene file, build a code scene) but asks first
    /// when the active scene has unsaved edits — opening a scene destroys the current one,
    /// so the changes would otherwise be lost without a word.
    /// </summary>
    public static void RequestSceneChange (Action change) {
        if (change is null) return;

        if (SceneManager.ActiveScene?.HasUnsavedChanges != true) {
            change();
            return;
        }

        _pendingSceneChange = change;
        _sceneChangeRequested = true;
    }

    private static void RunPendingSceneChange () {
        Action? change = _pendingSceneChange;
        _pendingSceneChange = null;
        change?.Invoke();
    }

    private void DrawSceneChangeConfirmation () {
        if (_sceneChangeRequested) {
            if (Inputs.Actions[Inputs.NavBack].pressed) {
                _pendingSceneChange = null;
                _sceneChangeRequested = false;
                return;
            }
            ImGui.OpenPopup("Unsaved Scene Changes##SceneSwitch");
            _sceneChangeRequested = false;
        }
        if (!ImGui.BeginPopupModal("Unsaved Scene Changes##SceneSwitch", ImGuiWindowFlags.AlwaysAutoResize)) return;

        ImGui.TextWrapped("The scene has unsaved changes. Save before switching?");
        if (_saveError is not null) ImGui.TextWrapped(_saveError);

        /// Escape cancels, Enter confirms the safe path (save, then switch).
        bool cancel = ImGui.IsKeyPressed(ImGuiKey.Escape);
        bool confirm = ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter);

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.12f, 0.48f, 0.18f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.16f, 0.62f, 0.24f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.08f, 0.36f, 0.12f, 1f));
        if (ImGui.Button("Save and Switch") || confirm) {
            if (SaveScene()) {
                ImGui.CloseCurrentPopup();
                RunPendingSceneChange();
            }
        }
        ImGui.PopStyleColor(3);
        ImGui.SameLine();
        if (ImGui.Button("Switch Without Saving")) {
            _saveError = null;
            ImGui.CloseCurrentPopup();
            RunPendingSceneChange();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel") || cancel) {
            _saveError = null;
            _pendingSceneChange = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    public static bool MaterialValuesChanged (Material material, Dictionary<string, object>? before) {
        if (before is null) return material.uniforms.Count > 0;
        if (material.uniforms.Count != before.Count) return true;
        foreach (KeyValuePair<string, object> kv in material.uniforms)
            if (!before.TryGetValue(kv.Key, out object? old) || !Equals(old, kv.Value)) return true;
        return false;
    }

    /// <summary>The material whose members the drawer is currently walking, if any.</summary>
    private static Material? _drawingMaterial;

    /// <summary>
    /// A collection entry changed. Scene contents become dirty, and when the collection is
    /// the uniform dictionary of the material being drawn its GPU cache has to be invalidated
    /// too — Material.Set normally raises Dirty, but the inspector writes the dictionary raw.
    /// </summary>
    private static void TouchCollection (object container) {
        if (_drawingMaterial is not null && ReferenceEquals(container, _drawingMaterial.uniforms))
            _drawingMaterial.Dirty = true;
        SceneManager.ActiveScene?.MarkDirty();
    }

    private static void ApplyListEntry (IList list, int index, object? applied) {
        if (index < list.Count) list[index] = applied;
        TouchCollection(list);
    }

    private static void ApplyDictionaryEntry (IDictionary dict, object key, object? applied) {
        if (dict.Contains(key)) dict[key] = applied;
        TouchCollection(dict);
    }

    /// <summary>
    /// Records one collection entry edit for undo. List/dictionary entries used to be written
    /// straight into the container, which is why edits inside lists and the material uniform
    /// dictionary never appeared in the history.
    /// </summary>
    private static void RecordListEntry (IList list, int index, object? previous, object? next) {
        EditorHistory.Record($"list:{RuntimeHelpers.GetHashCode(list)}:{index}",
            () => ApplyListEntry(list, index, previous),
            () => ApplyListEntry(list, index, next));
    }

    private static void RecordDictionaryEntry (IDictionary dict, object key, object? previous, object? next) {
        EditorHistory.Record($"dict:{RuntimeHelpers.GetHashCode(dict)}:{key}",
            () => ApplyDictionaryEntry(dict, key, previous),
            () => ApplyDictionaryEntry(dict, key, next));
    }

    public bool SaveScene () {
        try {
            SceneManager.Instance.ActiveSceneSave();
            _saveError = null;
            return SceneManager.ActiveScene?.HasUnsavedChanges != true;
        } catch (IOException ex) {
            _saveError = $"Could not save scene: {ex.Message}";
        } catch (UnauthorizedAccessException ex) {
            _saveError = $"Could not save scene: {ex.Message}";
        } catch (ArgumentException ex) {
            _saveError = $"Could not save scene: {ex.Message}";
        } catch (Newtonsoft.Json.JsonException ex) {
            _saveError = $"Could not serialize scene: {ex.Message}";
        }
        return false;
    }

    private void DrawDockHost (uint dockspaceId) {
        ImGuiViewportPtr viewport = ImGui.GetMainViewport();
        Vector2 hostPos = viewport.Pos + new Vector2(0, _toolbarHeight);
        Vector2 hostSize = viewport.Size - new Vector2(0, _toolbarHeight);

        ImGui.SetNextWindowPos(hostPos);
        ImGui.SetNextWindowSize(hostSize);
        ImGui.SetNextWindowViewport(viewport.ID);

        ImGuiWindowFlags hostFlags =
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNavFocus |
            ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoDocking;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);

        ImGui.Begin("##DockHost", hostFlags);
        ImGui.PopStyleVar(3);

        ImGui.DockSpace(dockspaceId, Vector2.Zero, ImGuiDockNodeFlags.PassthruCentralNode);

        ImGui.End();
    }

    public static void DrawTabContext (IEditorTab tab) {
        //if (ImGui.BeginPopupContextItem("##" + Name + "TabContext")) {
        PushPopupStyle();
        if (ImGui.BeginPopupContextItem("##TabContext")) {
            AutoClosePopup();

            if (ImGui.MenuItem("Close")) {
                tab.isActive = false;
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
        PopPopupStyle();
    }

    public static bool DrawComponent (Component component) {
        bool remove = false;

        ImGui.PushID(component.GetHashCode());
        if (component is not Transform) {
            /// The local switch, not the effective one: a disabled GameObject must not make
            /// every component appear unchecked.
            bool enabled = component.EnabledLocal;
            if (ImGui.Checkbox("##Enabled", ref enabled))
                component.EnabledLocal = enabled;
            ImGui.SameLine();
        }
        bool open = ImGui.CollapsingHeader(component.Name, ImGuiTreeNodeFlags.DefaultOpen);

        /// must come right after the header, it attaches to the last item
        PushPopupStyle();
        if (ImGui.BeginPopupContextItem("##ComponentContext")) {
            AutoClosePopup();

            ImGui.BeginDisabled(component is Transform);
            if (ImGui.MenuItem("Remove")) remove = true;
            ImGui.EndDisabled();
            ImGui.EndPopup();
        }
        PopPopupStyle();

        if (open) {
            if (_drawers.TryGetValue(component.GetType(), out var componentDrawer)) {
                componentDrawer(component);
            } else {
                component.DrawInspector();
            }
        }
        ImGui.PopID();

        return remove;
    }




    public static unsafe void SetAssetDragPayload (string path) {
        byte[] bytes = Encoding.UTF8.GetBytes(Path.GetFullPath(path) + '\0');
        fixed (byte* data = bytes)
            ImGui.SetDragDropPayload("ENGINE_ASSET_PATH", (IntPtr)data, (uint)bytes.Length);
    }
    public static unsafe void SetGameObjectDragPayload (GameObject gameObject) {
        byte[] bytes = BitConverter.GetBytes(gameObject.Id);
        fixed (byte* data = bytes)
            ImGui.SetDragDropPayload("ENGINE_GAMEOBJECT", (IntPtr)data, (uint)bytes.Length);
    }
    public static unsafe GameObject? AcceptGameObjectDragPayload (bool deliveryOnly = false) {
        ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload("ENGINE_GAMEOBJECT");
        if (payload.NativePtr == null || payload.DataSize != sizeof(long)) return null;
        if (deliveryOnly && !payload.IsDelivery()) return null;

        long id = Marshal.ReadInt64(payload.Data);
        return SceneManager.ActiveScene?.GameObjects.FirstOrDefault(gameObject => gameObject.Id == id);
    }
    public static unsafe string? AcceptAssetPathDragPayload (bool deliveryOnly = false) {
        ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload("ENGINE_ASSET_PATH");
        if (payload.NativePtr == null || payload.DataSize <= 1) return null;
        if (deliveryOnly && !payload.IsDelivery()) return null;
        return Marshal.PtrToStringUTF8(payload.Data, (int)payload.DataSize - 1);
    }

    public static void DrawObject (object target, IEnumerable<Attribute>? attributes = null) {
        if (_nodeBudget <= 0) {
            if (!_budgetWarned) {
                _budgetWarned = true;
                ImGui.TextDisabled("[inspector truncated: object graph too large]");
            }
            return;
        }

        /// Native handles and reflection types form huge cyclic graphs — never walk the same reference twice.
        if (!_visiting.Add(target)) {
            ImGui.TextDisabled("[cycle]");
            return;
        }

        _nodeBudget--;
        try {
            ImGui.PushID(target.GetHashCode());

            bool isCollection = target is IList or IDictionary
                && target is not (Vector2 or Vector3 or Vector4 or Quaternion);

            if (isCollection) {
                string? type = target.GetType().FullName;
                if (type is not null) 
                    DrawLabel(type, target, attributes);
            } else {
                foreach (MemberInfo member in GetMembersInOrder(target.GetType()))
                    DrawMember(target, member);
            }

            ImGui.PopID();
        } finally {
            _visiting.Remove(target);
        }
    }
    public static void DrawObject (Type staticType) {
        if (_nodeBudget <= 0) {
            if (!_budgetWarned) {
                _budgetWarned = true;
                ImGui.TextDisabled("[inspector truncated: object graph too large]");
            }
            return;
        }

        _nodeBudget--;
        ImGui.PushID(staticType.GetHashCode());

        foreach (MemberInfo member in GetStaticMembersInOrder(staticType))
            DrawMember((object?)null, member);

        ImGui.PopID();
    }
    public static IEnumerable<MemberInfo> GetStaticMembersInOrder (Type type) {
        if (_staticMembersCache.TryGetValue(type, out MemberInfo[]? cached)) return cached;

        MemberInfo[] members = type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(x => x.MemberType == MemberTypes.Field || x.MemberType == MemberTypes.Property)
            .OrderBy(x => x.MetadataToken)
            .ToArray();
        _staticMembersCache[type] = members;
        return members;
    }



    private static void DrawMember (object? target, MemberInfo member) {
        object? value;
        try {
            value = member switch {
                FieldInfo f => f.GetValue(target),
                PropertyInfo p when p.CanRead => p.GetValue(target),
                _ => null,
            };
        } catch {
            ImGui.TextDisabled($"{member.Name}: <unreadable>");
            return;
        }

        bool isWritable = member switch {
            FieldInfo f => !f.IsLiteral && !f.IsInitOnly,
            PropertyInfo p => p.CanWrite,
            _ => false,
        };

        if (!_attributesCache.TryGetValue(member, out Attribute[]? attrs)) {
            attrs = member.GetCustomAttributes().ToArray();
            _attributesCache[member] = attrs;
        }
        if (attrs.OfType<Hide>().Any()) return;

        Type memberType = member is FieldInfo field ? field.FieldType : ((PropertyInfo)member).PropertyType;

        /// Delegates are not editable, and walking one drags its Target — a closure that
        /// captures the renderer or a scene object — into the inspector graph. That recursion
        /// used to spend the whole node budget every frame the Graphics tab listed the
        /// post-process stack, which is where the "3 FPS with the Graphics tab open" came from.
        if (typeof(Delegate).IsAssignableFrom(memberType)) return;

        bool isAssetReference = typeof(IAsset).IsAssignableFrom(memberType);
        if (isAssetReference && (!isWritable || attrs.OfType<Readonly>().Any())) ImGui.BeginDisabled();
        object? drawn;
        if (isAssetReference) {
            drawn = DrawAssetReference(member.Name, value as IAsset, memberType);
            if (value is Material material && ImGui.TreeNodeEx($"Edit {member.Name}##Material", ImGuiTreeNodeFlags.DefaultOpen)) {
                /// Shader assignment is an asset drop slot rather than the raw field: Shader
                /// itself is [Hide] (its source path pair is serialization identity), but a
                /// material's program must be swappable from the Explorer — drag a .shader
                /// file onto the slot. FillDefaults then picks up the new shader's uniforms.
                DrawMaterialShaderSlot(material);
                DrawMaterialTextures(material);
                /// The inspector edits the uniform dictionary in place; Material.Set is what
                /// normally raises Dirty, so the renderer kept applying its cached uniforms
                /// and edits to smoothness/metallic showed no effect.
                DrawMaterialObject(material);
                ImGui.TreePop();
            }
        } else {
            drawn = DrawMember(member, value, attrs);
        }
        if (isAssetReference && (!isWritable || attrs.OfType<Readonly>().Any())) ImGui.EndDisabled();
        if (drawn is null || !isWritable) return;

        switch (member) {
            case FieldInfo f: f.SetValue(target, drawn); break;
            case PropertyInfo p when p.CanWrite: p.SetValue(target, drawn); break;
        }
        if (!Equals(value, drawn)) {
            if (target is ColliderComponent collider) collider.Refresh();
            /// Static members (the editor palette drawn through DrawObject(Type)) belong to
            /// the editor, not the scene — editing them must not mark the scene unsaved.
            if (target is not null) SceneManager.ActiveScene?.MarkDirty();

            /// Record the field edit for undo. The old value is the boxed snapshot read at
            /// the start of this frame; the new one is what the widget produced.
            if (target is not null && member is not null) {
                object? previous = value;
                object? next = drawn;
                void ApplyValue (object? applied) {
                    switch (member) {
                        case FieldInfo appliedField: appliedField.SetValue(target, applied); break;
                        case PropertyInfo appliedProperty when appliedProperty.CanWrite: appliedProperty.SetValue(target, applied); break;
                    }
                    if (target is ColliderComponent appliedCollider) appliedCollider.Refresh();
                    SceneManager.ActiveScene?.MarkDirty();
                }
                EditorHistory.Record($"{RuntimeHelpers.GetHashCode(target)}:{member.Name}",
                    () => ApplyValue(previous), () => ApplyValue(next));
            }
        }
    }

    public static IEnumerable<MemberInfo> GetMembersInOrder (Type? type) {
        if (type is null) return Array.Empty<MemberInfo>();
        if (_membersCache.TryGetValue(type, out MemberInfo[]? cached)) return cached;

        List<MemberInfo> result = new();
        List<Type> types = new();

        Type? current = type;
        while (current is not null && current != typeof(object)) {
            types.Insert(0, current);
            current = current.BaseType;
        }

        foreach (Type t in types) {
            MemberInfo[] members = t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(x => x.MemberType == MemberTypes.Field
                    || (x is PropertyInfo p && x.MemberType == MemberTypes.Property && p.GetIndexParameters().Length == 0))
                .Where(x => !x.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false))
                .OrderBy(x => x.MetadataToken).ToArray();

            foreach (MemberInfo member in members) {
                int index = result.FindIndex(x => x.Name == member.Name && x.MemberType == member.MemberType);
                if (0 <= index) result[index] = member;
                else result.Add(member);
            }
        }

        MemberInfo[] ordered = result.ToArray();
        _membersCache[type] = ordered;
        return ordered;
    }

    /// <summary>
    /// Asset slot: name button + drag-drop target. Returns the loaded asset when something was
    /// dropped in, otherwise null. Public so non-inspector panels (Graphics tab skybox) draw
    /// asset references exactly like the inspector does.
    /// </summary>
    public static unsafe object? DrawAssetReference (string label, IAsset? value, Type assetType) {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        /// The asset path is serialization identity, not something worth reading in every
        /// slot — show just the name, with the path in the hover tooltip, and clicking the
        /// slot selects the backing file in the Explorer.
        string display = value is null ? "None" : value.Name;
        /// Leading spaces leave room for the type chip drawn over the button's left edge.
        ImGui.Button($"     {display}##AssetSlot_{label}", new Vector2(-1, 0));
        Vector2 slotMin = ImGui.GetItemRectMin();
        Vector2 slotMax = ImGui.GetItemRectMax();
        if (value?.Path is { Length: > 0 } iconPath) {
            float iconSize = MathF.Min(16f, (slotMax.Y - slotMin.Y) - 4f);
            Vector2 iconMin = new(slotMin.X + 4f, slotMin.Y + ((slotMax.Y - slotMin.Y) - iconSize)*0.5f);
            AssetIcons.Draw(iconMin, iconMin + new Vector2(iconSize, iconSize), iconPath);
        }
        if (value?.Path is { Length: > 0 } hoverPath && ImGui.IsItemHovered())
            ImGui.SetTooltip(hoverPath);

        if (ImGui.IsItemClicked() && value?.Path is { Length: > 0 } assetPath)
            ExplorerTab.RevealAsset(assetPath);

        if (!ImGui.BeginDragDropTarget()) return null;
        ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload("ENGINE_ASSET_PATH");
        object? result = null;
        if (payload.NativePtr != null && payload.DataSize > 1) {
            string? path = Marshal.PtrToStringUTF8(payload.Data, (int)payload.DataSize - 1);
            if (!string.IsNullOrEmpty(path)) {
                /// A failed load must not take the editor down mid-drag: report it in the
                /// corner and leave the slot unchanged.
                try {
                    if (!Assets.SupportsAssetPath(assetType, path)) {
                        EditorToast.ShowWarning($"{Path.GetFileName(path)} can't be used as {assetType.Name}.");
                    } else {
                        var method = typeof(Assets).GetMethods(BindingFlags.Public | BindingFlags.Static)
                            .Single(m => m.Name == nameof(Assets.Load) && m.IsGenericMethodDefinition);
                        result = method.MakeGenericMethod(assetType).Invoke(null, [path]);
                    }
                } catch (Exception exception) {
                    Exception? cause = exception is TargetInvocationException { InnerException: not null } invocation
                        ? invocation.InnerException : exception;
                    Log.log($"Could not load '{path}' as {assetType.Name}: {cause.Message}", LogType.warning);
                    EditorToast.ShowWarning($"{Path.GetFileName(path)} could not be loaded as {assetType.Name}.");
                }
            }
        }
        ImGui.EndDragDropTarget();
        return result;
    }

    public static object? DrawMember (MemberInfo member, object? value, IEnumerable<Attribute>? attributes = null) {
        return DrawLabel(member.Name, value, attributes);
    }

    /// <summary>
    /// Draws a single field or property by name, with the object walk's set/undo/dirty
    /// bookkeeping. Custom component drawers use this for the members they leave to the
    /// generic drawer while hand-drawing the rest. Missing members are skipped rather than
    /// thrown — a drawer must survive the type changing under it.
    /// </summary>
    public static void DrawMember (object target, string memberName) {
        MemberInfo? member = GetMembersInOrder(target.GetType()).FirstOrDefault(m => m.Name == memberName);
        if (member is not null) DrawMember(target, member);
    }

    private static string _newShaderDefineName = string.Empty;
    private static string _newShaderDefineValue = string.Empty;

    /// <summary>Texture names the engine binds per view; they are not per-material slots.</summary>
    private static bool IsEngineTextureUniform (string name) => name is
        Engine.Graphics.Shader.uSkybox or Engine.Graphics.Shader.uEnvMap or Engine.Graphics.Shader.uScene or Engine.Graphics.Shader.uDepth
        or Engine.Graphics.Shader.uSunShadow or Engine.Graphics.Shader.uPointShadowMap;

    private static bool IsSamplerType (Silk.NET.OpenGL.UniformType type) =>
        type.ToString().StartsWith("Sampler", StringComparison.Ordinal);

    /// <summary>
    /// Texture slots for every sampler the material's shader declares. The raw textures
    /// dictionary only lists textures already assigned, so an empty material (the skybox
    /// material is the usual example) offered no way to apply one. Each slot accepts a
    /// drag from the Explorer; right-click clears it.
    /// </summary>
    public static void DrawMaterialTextures (Material material) {
        if (material.shader is null) return;

        List<string> slots = new();
        foreach (UniformInfo info in material.shader.ActiveUniforms.Values)
            if (IsSamplerType(info.Type) && !IsEngineTextureUniform(info.Name))
                slots.Add(info.Name);
        if (slots.Count == 0) return;

        if (!ImGui.TreeNodeEx("Textures", ImGuiTreeNodeFlags.DefaultOpen)) return;

        foreach (string name in slots) {
            material.textures.TryGetValue(name, out Engine.Graphics.Texture? current);
            object? picked = DrawAssetReference(name, current, typeof(Engine.Graphics.Texture));
            if (picked is Engine.Graphics.Texture dropped) {
                material.textures[name] = dropped;
                material.Dirty = true;
                SceneManager.ActiveScene?.MarkDirty();
            }
            if (current is not null && ImGui.BeginPopupContextItem($"##ClearTexture_{name}")) {
                if (ImGui.MenuItem("Clear texture")) {
                    material.textures.Remove(name);
                    material.Dirty = true;
                    SceneManager.ActiveScene?.MarkDirty();
                }
                ImGui.EndPopup();
            }
        }

        ImGui.TreePop();
    }

    /// <summary>
    /// Draws a material's members with the uniform-dictionary bookkeeping the inspector
    /// needs: values edited in the raw dictionary bypass Material.Set, so the snapshot marks
    /// the material Dirty and the renderer re-uploads on the next frame.
    /// </summary>
    public static void DrawMaterialObject (Material material) {
        Dictionary<string, object>? before = material.uniforms.Count > 0
            ? new Dictionary<string, object>(material.uniforms) : null;
        Material? previousDrawingMaterial = _drawingMaterial;
        _drawingMaterial = material;
        try {
            DrawObject(material);
        } finally {
            _drawingMaterial = previousDrawingMaterial;
        }
        if (MaterialValuesChanged(material, before)) material.Dirty = true;
    }

    /// <summary>
    /// Shader slot + compile-time defines for a material's program. The shader field itself
    /// is [Hide] (source paths are serialization identity), but materials need to be able to
    /// swap programs from the Explorer, and defines are the engine's GLSL modularity hook —
    /// editing one recompiles the program and bumps its Generation, so the material repicks
    /// its uniforms on the next Apply.
    /// </summary>
    public static void DrawMaterialShaderSlot (Material material) {
        object? picked = DrawAssetReference("Shader", material.shader, typeof(Engine.Graphics.Shader));
        if (picked is Engine.Graphics.Shader pickedShader && !ReferenceEquals(pickedShader, material.shader)) {
            Engine.Graphics.Shader previousShader = material.shader;
            Dictionary<string, object> previousUniforms = new(material.uniforms);
            ApplyMaterialShader(material, pickedShader);
            /// Swapping the program also reseeds the uniform dictionary, so both the shader
            /// and the uniforms before/after are captured to make the swap undoable.
            Dictionary<string, object> nextUniforms = new(material.uniforms);
            EditorHistory.Record($"material-shader:{RuntimeHelpers.GetHashCode(material)}",
                () => RestoreMaterialShader(material, previousShader, previousUniforms),
                () => RestoreMaterialShader(material, pickedShader, nextUniforms));
        }

        Engine.Graphics.Shader shader = material.shader;
        if (shader is null) return;

        if (!ImGui.TreeNodeEx("Shader defines", ImGuiTreeNodeFlags.DefaultOpen)) return;

        bool changed = false;
        foreach (string name in shader.Defines.Keys.ToArray()) {
            ImGui.PushID("define_" + name);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(name);
            ImGui.SameLine(MathF.Max(140f, ImGui.GetContentRegionAvail().X*0.35f));
            ImGui.SetNextItemWidth(-70f);
            string value = shader.Defines[name] ?? string.Empty;
            if (ImGui.InputText("##value", ref value, 128)) {
                string previousValue = shader.Defines[name] ?? string.Empty;
                shader.Defines[name] = value;
                RecordShaderDefine(shader, material, name, previousValue, value);
                changed = true;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("x")) {
                if (shader.Defines.Remove(name, out string? removedValue))
                    RecordShaderDefine(shader, material, name, removedValue, null);
                changed = true;
            }
            ImGui.PopID();
        }

        ImGui.SetNextItemWidth(MathF.Max(90f, ImGui.GetContentRegionAvail().X*0.35f));
        ImGui.InputTextWithHint("##newDefineName", "NAME", ref _newShaderDefineName, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-64f);
        ImGui.InputTextWithHint("##newDefineValue", "value", ref _newShaderDefineValue, 64);
        ImGui.SameLine();
        if (ImGui.SmallButton("Add") && !string.IsNullOrWhiteSpace(_newShaderDefineName)) {
            string defineName = _newShaderDefineName.Trim();
            string defineValue = _newShaderDefineValue.Trim();
            shader.Defines[defineName] = defineValue;
            RecordShaderDefine(shader, material, defineName, null, defineValue);
            _newShaderDefineName = string.Empty;
            _newShaderDefineValue = string.Empty;
            changed = true;
        }

        if (changed) {
            RecompileMaterialShader(shader);
            material.Dirty = true;
            SceneManager.ActiveScene?.MarkDirty();
        }
        ImGui.TreePop();
    }

    private static void ApplyMaterialShader (Material material, Engine.Graphics.Shader shader) {
        material.shader = shader;
        material.FillDefaults();
        material.Dirty = true;
        SceneManager.ActiveScene?.MarkDirty();
    }

    private static void RestoreMaterialShader (Material material, Engine.Graphics.Shader shader,
        Dictionary<string, object> uniforms) {
        material.shader = shader;
        material.uniforms.Clear();
        foreach (KeyValuePair<string, object> uniform in uniforms) material.uniforms[uniform.Key] = uniform.Value;
        material.Dirty = true;
        SceneManager.ActiveScene?.MarkDirty();
    }

    /// <summary>Recompiles a shader after its defines changed, logging instead of throwing.</summary>
    private static void RecompileMaterialShader (Engine.Graphics.Shader shader) {
        try {
            shader.Recompile();
            Log.log($"Shader '{shader.Name}': recompiled with {shader.Defines.Count} define(s)");
        } catch (Exception exception) {
            Log.log($"Shader '{shader.Name}' failed to recompile: {exception.Message}", LogType.error);
        }
    }

    private static void RecordShaderDefine (Engine.Graphics.Shader shader, Material material,
        string name, string? previous, string? next) {
        void Apply (string? value) {
            if (value is null) shader.Defines.Remove(name);
            else shader.Defines[name] = value;
            RecompileMaterialShader(shader);
            material.Dirty = true;
            SceneManager.ActiveScene?.MarkDirty();
        }
        EditorHistory.Record($"shader-define:{RuntimeHelpers.GetHashCode(shader)}:{name}",
            () => Apply(previous), () => Apply(next));
    }

    public static void DrawVar<T> (string label, ref T value, IEnumerable<Attribute>? attributes = null) {
        object? result = DrawLabel(label, value, attributes);
        if (result is not null) value = (T)result;
    }
    /// Flags for every [DrawColor] field: show the 0-1 colour-space components as floats.
    /// ImGui's default is byte-style 0-255 display, which made every editor colour look like
    /// it lived in a different unit than the shader uniforms it feeds.
    private const ImGuiColorEditFlags ColorFlags =
        ImGuiColorEditFlags.DisplayRGB | ImGuiColorEditFlags.Float;

    public static object? DrawLabel (string label, object? value, IEnumerable<Attribute>? attributes = null) {
        //label = Utils.NameCapital(label);
        bool isReadonly = false;
        float step = valueStep;
        bool isRaw = false;
        bool isColor = false;
        Engine.Range? range = null;

        if (attributes is not null) {
            Attribute[] attrs = attributes as Attribute[] ?? attributes.ToArray();

            if (attrs.OfType<Hide>().Any()) return null;

            InspectorName? drawName = attrs.OfType<InspectorName>().FirstOrDefault();
            if (drawName is not null) label = drawName.Name;

            isReadonly = attrs.OfType<Readonly>().Any();

            ChangeStep? changeSpeed = attrs.OfType<ChangeStep>().FirstOrDefault();
            if (changeSpeed is not null) step = changeSpeed.Step;

            isRaw = attrs.OfType<Raw>().Any();
            isColor = attrs.OfType<DrawColor>().Any();
            range = attrs.OfType<Engine.Range>().FirstOrDefault();

            if (attrs.OfType<Separator>().Any()) ImGui.Separator();
        }

        if (isReadonly) ImGui.BeginDisabled(true);

        bool isCollection = (value is IList or IDictionary || (value?.GetType().IsGenericType == true &&
            value.GetType().GetGenericTypeDefinition() == typeof(System.Collections.Concurrent.ConcurrentQueue<>)))
            && value is not (Vector2 or Vector3 or Vector4 or Quaternion);
        bool isNestedObject = value is GameObject or Component or Material or PostProcessPass or LogEntry
            || (!isCollection && !IsSimpleValue(value));
        bool isRow = drawInverted && !isCollection && !isNestedObject;
        if (isRow) {
            InvertedOrder(ref label);
        }

        object? result = null;
        switch (value) {
            case int i:
                if (ImGui.DragInt(label, ref i)) result = i;
                break;
            case uint ui:
                if (DragUInt(label, ref ui)) result = ui;
                break;
            case long l:
                int temp_i = (int)l;
                if (ImGui.DragInt(label, ref temp_i)) result = (long)temp_i;
                break;
            case float f:
                if (range is not null) {
                    if (DrawSliderFloat(label, ref f, range.Min, range.Max)) result = f;
                } else if (ImGui.DragFloat(label, ref f, step, 0, 0, "%.2f")) result = f;
                break;
            case double d:
                float temp_f = (float)d;
                if (ImGui.DragFloat(label, ref temp_f, step, 0, 0, "%.4f")) result = (double)temp_f;
                break;
            case bool b:
                if (ImGui.Checkbox(label, ref b)) result = b;
                break;
            case string s:
                if (ImGui.InputText(label, ref s, 256)) result = s;
                break;
            case Enum e:
                Array values = Enum.GetValues(e.GetType());
                string[] names = Enum.GetNames(e.GetType());
                int current = Array.IndexOf(values, e);
                if (ImGui.Combo(label, ref current, names, names.Length)) result = values.GetValue(current);
                break;
            case Guid g:
                string temp_s = g.ToString();
                if (ImGui.InputText(label, ref temp_s, 256)) result = temp_s;
                break;
            case Vector2 v2:
                if (isColor) {
                    Vector3 rg = new(v2.X, v2.Y, 0);
                    /// Colors are 0-1 colour-space values; without the flags ImGui prints
                    /// them as 0-255 byte values, which reads as a different unit entirely.
                    if (ImGui.ColorEdit3(label, ref rg, ColorFlags)) result = new Vector2(rg.X, rg.Y);
                } else {
                    if (ImGui.DragFloat2(label, ref v2, step, 0, 0, "%.2f")) result = v2;
                }
                break;
            case Vector3 v3:
                if (isColor) {
                    if (ImGui.ColorEdit3(label, ref v3, ColorFlags)) result = v3;
                    //if (ImGui.ColorPicker3(label, ref v3)) result = v3;
                } else {
                    if (ImGui.DragFloat3(label, ref v3, step, 0, 0, "%.2f")) result = v3;
                }
                break;
            case Vector4 v4:
                if (isColor) {
                    if (ImGui.ColorEdit4(label, ref v4, ColorFlags)) result = v4;
                    //if (ImGui.ColorPicker4(label, ref v4)) result = v4;
                } else {
                    if (ImGui.DragFloat4(label, ref v4, step, 0, 0, "%.2f")) result = v4;
                }
                break;
            case Quaternion q:
                Vector4 temp_v4 = new Vector4(q.X, q.Y, q.Z, q.W);
                if (ImGui.DragFloat4(label, ref temp_v4, step, 0, 0, "%.2f"))
                    result = new Quaternion(temp_v4.X, temp_v4.Y, temp_v4.Z, temp_v4.W);
                break;
            case IList list when value is not (Vector2 or Vector3 or Vector4 or Quaternion):
                attributes = attributes?.Where(x => x.GetType() != typeof(InspectorName));
                if (isRaw) {
                    for (int i = 0; i < list.Count; i++) {
                        object? entryValue = list[i];
                        object? drawn = DrawLabel($"{entryValue?.GetType().Name}[{i}]", entryValue, attributes);
                        if (drawn is null || Equals(drawn, entryValue)) continue;
                        list[i] = drawn;
                        TouchCollection(list);
                        RecordListEntry(list, i, entryValue, drawn);
                    }
                } else {
                    if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                        for (int i = 0; i < list.Count; i++) {
                            object? entryValue = list[i];
                            object? drawn = DrawLabel($"{entryValue?.GetType().Name}[{i}]", entryValue, attributes);
                            if (drawn is null || Equals(drawn, entryValue)) continue;
                            list[i] = drawn;
                            TouchCollection(list);
                            RecordListEntry(list, i, entryValue, drawn);
                        }
                        ImGui.TreePop();
                    }
                }
                break;
            case IDictionary dict:
                /// Material textures are drawn as per-sampler slots by DrawMaterialTextures;
                /// the raw dictionary row would only duplicate them.
                if (_drawingMaterial is not null && ReferenceEquals(dict, _drawingMaterial.textures)) break;
                attributes = attributes?.Where(x => x.GetType() != typeof(InspectorName));
                if (isRaw) {
                    foreach (object key in dict.Keys) {
                        object? entryValue = dict[key];
                        object? drawn = DrawLabel(key.ToString()!, entryValue, attributes);
                        if (drawn is null || Equals(drawn, entryValue)) continue;
                        dict[key] = drawn;
                        TouchCollection(dict);
                        RecordDictionaryEntry(dict, key, entryValue, drawn);
                    }
                } else {
                    if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                        /// Iterate a snapshot: the entry widgets never add or remove keys,
                        /// but a dictionary edited by script during the draw would throw.
                        foreach (object key in dict.Keys.Cast<object>().ToArray()) {
                            object? entryValue = dict[key];
                            object? drawn = DrawLabel(key.ToString()!, entryValue, attributes);
                            if (drawn is null || Equals(drawn, entryValue)) continue;
                            dict[key] = drawn;
                            TouchCollection(dict);
                            RecordDictionaryEntry(dict, key, entryValue, drawn);
                        }
                        ImGui.TreePop();
                    }
                }
                break;
            case object o when o.GetType().IsGenericType && o.GetType().GetGenericTypeDefinition() == typeof(System.Collections.Concurrent.ConcurrentQueue<>):
                attributes = attributes?.Where(x => x.GetType() != typeof(InspectorName));
                IEnumerable queueEnumerable = (IEnumerable)o;
                object[] entries = queueEnumerable.Cast<object>().ToArray();
                ImGui.BeginDisabled(true);
                if (isRaw) {
                    for (int i = 0; i < entries.Length; i++) {
                        DrawLabel($"##{entries[i]?.GetType().Name}[{i}]", entries[i], attributes);
                    }
                } else {
                    if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                        for (int i = 0; i < entries.Length; i++) {
                            //DrawLabel($"##{entries[i]?.GetType().Name}[{i}]", entries[i], attributes);
                            DrawLabel("##", entries[i], attributes);
                        }
                        ImGui.TreePop();
                    }
                }
                ImGui.EndDisabled();
                break;

            case object o when o.GetType().IsGenericType && o.GetType().GetGenericTypeDefinition() == typeof(KeyValuePair<,>):
                object kvpKey = o.GetType().GetProperty("Key")!.GetValue(o)!;
                object? kvpVal = o.GetType().GetProperty("Value")!.GetValue(o);
                result = DrawLabel(kvpKey.ToString()!, kvpVal, attributes);
                break;

            case GameObject go:
                ImGui.BeginDisabled();
                temp_s = go.Name;
                if (ImGui.InputText(label, ref temp_s, 256)) result = temp_s;
                ImGui.EndDisabled();
                break;
            case Transform tr:
                ImGui.BeginDisabled();
                temp_s = tr.gameObject is not null ? tr.gameObject.Name : "null";
                if (ImGui.InputText(label, ref temp_s, 256)) result = temp_s;
                ImGui.EndDisabled();
                break;
            case Material mat:
                if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                    DrawMaterialShaderSlot(mat);
                    DrawMaterialTextures(mat);
                    /// The drawer writes uniform dictionary values directly (through the
                    /// raw Dictionary branch), bypassing Material.Set and its Dirty flag.
                    DrawMaterialObject(mat);
                    ImGui.TreePop();
                }
                break;
            case Mesh mesh:
                temp_s = mesh.Name;
                if (ImGui.InputText(label, ref temp_s, 256)) result = temp_s;
                break;
            case IAsset asset:
                result = DrawAssetReference(label, asset, asset.GetType());
                break;
            case PostProcessPass ppp:
                if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                    DrawObject(ppp);
                    ImGui.TreePop();
                }
                break;
            case LogEntry log:
                ImGui.BeginDisabled();
                if (ImGui.InputText(label, ref log.text, 256)) result = log.text;
                ImGui.EndDisabled();
                break;

            case Type t:
                ImGui.BeginDisabled();
                temp_s = t.FullName ?? t.Name;
                ImGui.InputText(label, ref temp_s, 256);
                ImGui.EndDisabled();
                break;
            case Delegate del:
                /// Shown as a read-only row. Recursing into a delegate walks its Target
                /// closure and from there the whole owner object graph — see DrawMember.
                ImGui.BeginDisabled();
                string delegateName = del.GetType().Name;
                ImGui.InputText(label, ref delegateName, 256);
                ImGui.EndDisabled();
                break;
            case MemberInfo mi:
                ImGui.BeginDisabled();
                temp_s = mi.Name;
                ImGui.InputText(label, ref temp_s, 256);
                ImGui.EndDisabled();
                break;
            case null:
                ImGui.BeginDisabled();
                string nullLabel = "null";
                ImGui.InputText(label, ref nullLabel, 256);
                ImGui.EndDisabled();
                break;
            default:
                //ImGui.TextDisabled($"[fallback] {value}");
                if (value is null) {
                    ImGui.TextDisabled("[fallback] null");
                    break;
                }
                if (_depth >= maxDepth) {
                    ImGui.TextDisabled($"[max depth] {label}");
                    break;
                }

                _depth++;
                if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                    DrawObject(value, attributes);
                    ImGui.TreePop();
                }
                _depth--;
                break;
        }

        if (isReadonly) ImGui.EndDisabled();

        return result;
    }
    private static unsafe bool DragUInt (string label, ref uint value, float speed = 1f, uint min = 0, uint max = 0) {
        fixed (uint* p = &value) {
            return ImGui.DragScalar(label, ImGuiDataType.U32, (IntPtr)p, speed,
                (IntPtr)(&min), (IntPtr)(&max));
        }
    }

    /// <summary>
    /// Slider that jumps its handle to the clicked position and turns into a text
    /// field on double-click so an exact value can be typed.
    /// </summary>
    private static bool DrawSliderFloat (string label, ref float value, float min, float max) {
        if (_sliderEditLabel == label) {
            ImGui.SetNextItemWidth(-1);
            if (_sliderEditFocus) {
                ImGui.SetKeyboardFocusHere();
                _sliderEditFocus = false;
            }
            bool submitted = ImGui.InputFloat(label, ref _sliderEditValue, 0f, 0f, "%.2f",
                ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
            if (ImGui.IsItemDeactivated()) {
                _sliderEditLabel = null;
                if (submitted || ImGui.IsItemDeactivatedAfterEdit()) {
                    value = Math.Clamp(_sliderEditValue, min, max);
                    return true;
                }
            }
            return false;
        }

        bool changed = ImGui.SliderFloat(label, ref value, min, max, "%.2f", ImGuiSliderFlags.AlwaysClamp);
        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) {
            _sliderEditLabel = label;
            _sliderEditValue = value;
            _sliderEditFocus = true;
        }
        return changed;
    }


    public static void InvertedOrder (ref string label) {
        float labelWidth = MathF.Max(ImGui.GetContentRegionAvail().X*labelRatio, minLabelWidth);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(labelWidth);
        ImGui.SetNextItemWidth(-1);
        label = "##" + label;
    }


    private void RegisterTypes () {
        List<MethodInfo> drawMethods = Assembly.GetExecutingAssembly()
            .GetTypes()
            .Where(t => t.IsAbstract && t.IsSealed) /// static classes
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.Name == "DrawInspector" && m.GetParameters().Length == 1)
            .Where(m => typeof(Component).IsAssignableFrom(m.GetParameters()[0].ParameterType))
            .ToList();

        foreach (var kv in ComponentsManager.Instance.Components) {
            Type componentType = kv.Key;

            MethodInfo? best = drawMethods
                .Where(m => m.GetParameters()[0].ParameterType.IsAssignableFrom(componentType))
                .OrderByDescending(m => InheritanceDepth(m.GetParameters()[0].ParameterType))
                .FirstOrDefault();

            if (best is null) continue;

            MethodInfo method = best; /// capture per-iteration
            _drawers.Add(componentType, c => method.Invoke(null, new object[] { c }));

            //Log.log("EditorUI.ComponentRegister", componentType.Name, "->", method.DeclaringType?.Name);
        }
    }

    private static int InheritanceDepth (Type? t) {
        int depth = 0;
        while (t != null) {
            depth++;
            t = t.BaseType;
        }
        return depth;
    }

    private static bool IsSimpleValue (object? value) {
        return value is null or int or uint or long or float or double or bool or string
            or Enum or Guid or Vector2 or Vector3 or Vector4 or Quaternion
            or Type or MemberInfo or Assembly or Module;
    }


    public Vector2 UpdateAvail () {
        if (_docked) sceneAvail = getSceneAvail();
        return sceneAvail;
    }
    public Vector2 getSceneAvail () {
        Vector2 avail = ImGui.GetContentRegionAvail();
        Vector2 _sceneAvail = new Vector2(MathF.Max(MathF.Floor(avail.X), 1), MathF.Max(MathF.Floor(avail.Y), 1));
        return _sceneAvail;
    }

    /// <summary>
    /// Draws the rebindable shortcut table. Opened from Tools > Shortcuts; bindings are
    /// applied on Enter and saved with the Save button (Ctrl+S style chords are accepted
    /// while typing too, so the table itself is editable without firing them).
    /// </summary>
    private void DrawShortcutsWindow () {
        if (!_showShortcuts) return;

        ImGui.SetNextWindowSize(new Vector2(520f, 0f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowPos(new Vector2(220f, 140f), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Shortcuts", ref _showShortcuts, ImGuiWindowFlags.NoCollapse)) {
            ImGui.End();
            return;
        }

        ImGui.TextDisabled("Chords: Ctrl+Shift+Z, Alt+F, F. Enter applies a binding.");
        ImGui.Separator();

        if (ImGui.BeginTable("##shortcutTable", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg)) {
            ImGui.TableSetupColumn("Command", ImGuiTableColumnFlags.WidthStretch, 0.55f);
            ImGui.TableSetupColumn("Binding", ImGuiTableColumnFlags.WidthStretch, 0.45f);
            ImGui.TableHeadersRow();

            foreach (EditorShortcuts.Entry entry in EditorShortcuts.Entries) {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(entry.Name);

                ImGui.TableNextColumn();
                ImGui.PushID(entry.Name);
                string binding = entry.Binding;
                ImGui.SetNextItemWidth(-1f);
                bool apply = ImGui.InputText("##binding", ref binding, 64,
                    ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
                /// A bound key that is currently held would be re-applied every frame while
                /// the field is focused; only commit on Enter.
                if (apply && !string.IsNullOrWhiteSpace(binding)) {
                    entry.Binding = binding;
                    entry.Parse();
                    if (entry.Key == Keys.None) {
                        Log.log($"Shortcut '{entry.Name}': '{binding}' is not a key chord", LogType.warning);
                    } else {
                        EditorShortcuts.Save();
                    }
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        ImGui.Separator();
        if (ImGui.Button("Reset Defaults")) EditorShortcuts.ResetDefaults();
        ImGui.SameLine();
        ImGui.TextDisabled("Saved to Data/EditorShortcuts.json");
        ImGui.End();
    }
    private static bool _showShortcuts;

    /// Mouse position remapped into Scene FBO pixel space, or null if outside the panel
    public void UpdateInput () {
        Inputs.MousePos = Inputs.MousePos_Window - _sceneRectMin;

        if (!isSceneUIHovered) {
            Inputs.isMouseOver = false;
            return;
        }
        if (Inputs.MousePos.X < 0 || Inputs.MousePos.Y < 0 ||
            sceneAvail.X < Inputs.MousePos.X || sceneAvail.Y < Inputs.MousePos.Y) {
            Inputs.isMouseOver = false;
        }

        Inputs.isMouseOver = true;
    }

    public void SetDock () {
        ImGuiIOPtr io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
    }

    private string? _pendingFont;
    private bool _fontChangeRequested;

    /// <summary>Queues a font change; it is applied between frames, never mid-frame.</summary>
    public void RequestFont (string? fontName) {
        _pendingFont = fontName;
        _fontChangeRequested = true;
    }

    /// <summary>Applies the persisted font preference (null = built-in ImGui font).</summary>
    private void ApplyPreferredFont () {
        RequestFont(EditorPreferences.Font);
        ApplyPendingFont();
    }

    private void ApplyPendingFont () {
        if (!_fontChangeRequested) return;
        _fontChangeRequested = false;

        string? fontName = _pendingFont;
        if (string.IsNullOrWhiteSpace(fontName)) {
            ResetFont();
            return;
        }

        string? path = ResolveFontPath(fontName);
        if (path is null) {
            Log.log($"Editor font '{fontName}' was not found; using the built-in font.", LogType.warning);
            ResetFont();
            return;
        }

        try {
            SetFont(File.ReadAllBytes(path));
        } catch (IOException ex) {
            Log.log($"Could not load editor font '{fontName}': {ex.Message}", LogType.warning);
            ResetFont();
        }
    }

    private static string? ResolveFontPath (string fontName) {
        string fileName = Path.HasExtension(fontName) ? fontName : fontName + ".ttf";
        string[] folders = { Dirs.Fonts, Path.Combine(Dirs.AssetsPath, "fonts") };
        foreach (string folder in folders) {
            string path = Path.Combine(folder, fileName);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>Font files under src/Fonts, without the extension, sorted for a combo box.</summary>
    public static IEnumerable<string> AvailableFonts () {
        string folder = Directory.Exists(Dirs.Fonts) ? Dirs.Fonts : Path.Combine(Dirs.AssetsPath, "fonts");
        if (!Directory.Exists(folder)) return Array.Empty<string>();

        return Directory.GetFiles(folder, "*.ttf")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static float ResolveFontSize () =>
        Math.Clamp(EditorPreferences.FontSize, EditorPreferences.MinFontSize, EditorPreferences.MaxFontSize);

    public /*unsafe*/ void SetFont (byte[] fontData) {
        ImGuiIOPtr io = ImGui.GetIO();
        io.Fonts.Clear();

        IntPtr fontPtr = Marshal.AllocHGlobal(fontData.Length);
        Marshal.Copy(fontData, 0, fontPtr, fontData.Length);

        io.Fonts.AddFontFromMemoryTTF(fontPtr, fontData.Length, ResolveFontSize());
        /// don't free fontPtr — ImGui takes ownership (FontDataOwnedByAtlas defaults true) and frees it internally

        io.Fonts.Build();
        RecreateFontDeviceTexture();
    }

    /// <summary>Restores the built-in ImGui font at the preferred size.</summary>
    private unsafe void ResetFont () {
        ImGuiIOPtr io = ImGui.GetIO();
        io.Fonts.Clear();

        ImFontConfigPtr config = ImGuiNative.ImFontConfig_ImFontConfig();
        config.SizePixels = ResolveFontSize();
        /// AddFontDefault copies the config, so the native allocation can be released here.
        io.Fonts.AddFontDefault(config);
        ImGuiNative.ImFontConfig_destroy(config);

        io.Fonts.Build();
        RecreateFontDeviceTexture();
    }

    /// <summary>Re-uploads the atlas to the GPU — backend-specific, so resolve it by reflection.</summary>
    private void RecreateFontDeviceTexture () {
        var method = typeof(ImGuiController).GetMethod("RecreateFontDeviceTexture",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        method?.Invoke(ImGUI, null);
    }



    public void Dispose () {
        if (_isClosing) return;
        _isClosing = true;
        ImGUI.Dispose();
    }

}
