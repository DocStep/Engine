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

        /// A captured drag cannot survive losing the window: the mouse-up would go to
        /// another app and the pointer would stay locked in raw mode.
        Windows.Window.FocusChanged += OnWindowFocusChanged;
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

        /// Queued pointer events must be submitted before the ImGui frame starts.
        UpdateMouseWrapping();

        ImGUI.Update((float)Time.unscaledDeltaTime);
        EditorShortcuts.Update();
        ApplyHarnessSelection();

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
        _harnessSelectDone = true;
    }

    /// <summary>True while a value drag owns the pointer in raw (hidden, locked) mode.</summary>
    private static bool _dragCaptured;
    /// <summary>Rect of the widget being dragged, in screen coordinates; the pointer is put
    /// back over it when the captured drag ends so the hand does not have to move back.</summary>
    private static Vector2 _dragItemMin, _dragItemMax;
    /// <summary>A widget recorded its rect during the current capture. Cleared when a capture
    /// starts, so a drag with no value widget (a window grip, a scrollbar) never restores to
    /// the previous drag's widget.</summary>
    private static bool _dragItemRecorded;
    /// <summary>Where the drag "handle" sits along the recorded item (0 = left, 1 = right),
    /// for widgets with a knob (sliders). Null for drag fields, whose whole rect is the handle.</summary>
    private static float? _dragHandleFraction;
    /// <summary>Set by the slider path while it submits; consumed by RememberDragItemRect.</summary>
    private static float? _pendingDragHandleFraction;
    /// <summary>Snapshot of the popup owner's rect (the toolbar button that opened it).</summary>
    private static Vector2 _popupOwnerMin = new Vector2(-1f);
    private static Vector2 _popupOwnerMax = new Vector2(-1f);
    private static string? _popupOwnerId;

    /// <summary>
    /// Captures the pointer for the duration of a value drag. ImGui moves a slider by the
    /// distance between the pointer and where it was pressed, but the OS pointer stops at
    /// the screen edge, so a long slider could only be dragged across one screen-width.
    /// While the drag is active the pointer is switched to raw mode: the OS cursor is
    /// hidden and stays in place, and its reported position keeps accumulating raw motion
    /// past any edge, so ImGui keeps receiving the virtual pointer and the value follows
    /// the hand all the way. (Teleporting the pointer to the opposite edge — the previous
    /// approach — made the value jump: ImGui's backend re-feeds the real position every
    /// frame, silently overwriting the synthetic virtual one.)
    /// </summary>
    private static void UpdateMouseWrapping () {
        ImGuiIOPtr io = ImGui.GetIO();

        /// ImGui's mouse state lags the window by one frame: this method runs before
        /// ImGui.NewFrame, so io.MouseDown still reports last frame's button. Sampling the live
        /// Silk button ends the captured drag on the frame the user actually lets go, instead
        /// of leaving the hidden pointer in place for one extra frame and making the restore
        /// jump look asynchronous. The value itself is already final — ImGui applied the last
        /// drag delta on the previous frame.
        if (_dragCaptured && Windows.Input is { Mice.Count: > 0 }
            && !Windows.Input.Mice[0].IsButtonPressed(Silk.NET.Input.MouseButton.Left)) {
            EndDragCapture();
            return;
        }

        /// A genuine value drag: the button went down on an active widget and has since moved
        /// past ImGui's drag threshold. The threshold matters — with 0f every plain click
        /// (a combo item, a checkbox, a tab) counted as a drag, so clicking anything hid and
        /// locked the pointer, and selecting a render mode looked like the app had frozen.
        /// A press that has not moved yet, a text field and a pointer already owned by the
        /// scene/game view must all stay visible.
        bool dragging = Inputs.isMouseVisible
            && io.MouseDown[0]
            && ImGui.IsAnyItemActive()
            && !io.WantTextInput
            && ImGui.IsMouseDragging(ImGuiMouseButton.Left);

        if (!dragging) {
            EndDragCapture();
            return;
        }

        if (_dragCaptured) return;
        if (Windows.Input is null || Windows.Input.Mice.Count == 0) return;
        if (!Windows.Input.Mice[0].Cursor.IsSupported(Silk.NET.Input.CursorMode.Raw)) return;

        Windows.Input.Mice[0].Cursor.CursorMode = Silk.NET.Input.CursorMode.Raw;
        _dragCaptured = true;
        _dragItemRecorded = false;
        _dragHandleFraction = null;
    }

    /// <summary>Called while a value widget is being submitted, to remember where it is.</summary>
    private static void RememberDragItemRect () {
        _dragItemMin = ImGui.GetItemRectMin();
        _dragItemMax = ImGui.GetItemRectMax();
        _dragItemRecorded = true;
        _dragHandleFraction = _pendingDragHandleFraction;
        _pendingDragHandleFraction = null;
    }

    /// <summary>
    /// Restores the visible pointer at the end of a captured drag. Skips the restore when
    /// something else (the scene view) took the pointer in the meantime and owns its mode.
    /// </summary>
    private static void EndDragCapture () {
        if (!_dragCaptured) return;
        _dragCaptured = false;
        if (!Inputs.isMouseVisible) return;
        if (Windows.Input is null || Windows.Input.Mice.Count == 0) return;

        Silk.NET.Input.IMouse mouse = Windows.Input.Mice[0];
        mouse.Cursor.CursorMode = Silk.NET.Input.CursorMode.Normal;

        /// The captured drag moved the value while the OS pointer stayed put, so the widget
        /// and its handle ended up somewhere else. Put the pointer back on the handle instead
        /// of at the drag start, so the hand is already on it when the drag ends. A drag that
        /// never touched one of our value widgets (a window resize grip, a scrollbar) records
        /// no rect — then the pointer simply reappears where the OS left it.
        ///
        /// The rect is from the last frame the widget was active, which is the frame before
        /// the release: ImGui processes the mouse-up after this method has already run, so the
        /// recorded frame is always slightly older than the frame this restore happens on.
        /// Checking freshness by frame distance therefore never matched, which is why the
        /// pointer used to stay at the hidden spot after every drag.
        if (_dragItemRecorded) {
            Vector2 size = _dragItemMax - _dragItemMin;
            Vector2 target = _dragItemMin + size*0.5f;

            if (_dragHandleFraction is float fraction) {
                /// Slider knobs follow the value, so the center of a long slider is not where
                /// the knob is. ImGui lays the knob on the track inset by the frame padding:
                /// keep clear of both ends.
                ImGuiStylePtr style = ImGui.GetStyle();
                float padding = MathF.Min(style.FramePadding.X, size.X*0.25f);
                float grab = MathF.Min(style.GrabMinSize, size.X - padding*2f);
                if (grab < 0f) grab = 0f;
                target.X = _dragItemMin.X + padding + grab*0.5f
                    + (size.X - padding*2f - grab)*Math.Clamp(fraction, 0f, 1f);
            }

            /// Through WindowInput so the engine's delta tracking does not see the jump.
            WindowInput.TeleportMouse(target);
        }
        _dragItemRecorded = false;
        _dragHandleFraction = null;
    }

    private static void OnWindowFocusChanged (bool focused) {
        if (!focused) EndDragCapture();
    }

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
        if (SceneManager.ActiveScene?.IsDirty != true) return true;

        _closeConfirmationRequested = true;
        return false;
    }
    private bool OnNavBackRequest () {
        /// Escape never closes the editor on its own, and it only prompts when there are
        /// actually unsaved changes — a freshly loaded scene is clean, so nothing pops up.
        if (!_closeConfirmed && SceneManager.ActiveScene?.IsDirty == true)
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

        ImGui.TextWrapped(SceneManager.ActiveScene?.IsDirty == true
            ? "The scene has unsaved changes. Save before closing?"
            : "Save the scene before closing?");
        if (_saveError is not null) ImGui.TextWrapped(_saveError);
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.12f, 0.48f, 0.18f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.16f, 0.62f, 0.24f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.08f, 0.36f, 0.12f, 1f));
        if (ImGui.Button("Save and Close")) {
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
        if (ImGui.Button("Cancel")) {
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
        if (ImGui.Button("OK")) {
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

        if (SceneManager.ActiveScene?.IsDirty != true) {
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

        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.12f, 0.48f, 0.18f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.16f, 0.62f, 0.24f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.08f, 0.36f, 0.12f, 1f));
        if (ImGui.Button("Save and Switch")) {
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
        if (ImGui.Button("Cancel")) {
            _saveError = null;
            _pendingSceneChange = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndPopup();
    }

    private static bool MaterialValuesChanged (Material material, Dictionary<string, object>? before) {
        if (before is null) return material.uniforms.Count > 0;
        if (material.uniforms.Count != before.Count) return true;
        foreach (KeyValuePair<string, object> kv in material.uniforms)
            if (!before.TryGetValue(kv.Key, out object? old) || !Equals(old, kv.Value)) return true;
        return false;
    }

    public bool SaveScene () {
        try {
            SceneManager.Instance.ActiveSceneSave();
            _saveError = null;
            return SceneManager.ActiveScene?.IsDirty != true;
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
            bool enabled = component.Enabled;
            if (ImGui.Checkbox("##Enabled", ref enabled))
                component.Enabled = enabled;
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
                /// The inspector edits the uniform dictionary in place; Material.Set is what
                /// normally raises Dirty, so the renderer kept applying its cached uniforms
                /// and edits to smoothness/metallic showed no effect. Snapshot the uniforms
                /// around the drawer and mark the material dirty when one changed.
                Dictionary<string, object>? uniformsBefore = new(material.uniforms);
                DrawObject(material);
                if (MaterialValuesChanged(material, uniformsBefore)) material.Dirty = true;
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

    static unsafe object? DrawAssetReference (string label, IAsset? value, Type assetType) {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        /// The asset path is serialization identity, not something worth reading in every
        /// slot — show just the name, with the path in the hover tooltip, and clicking the
        /// slot selects the backing file in the Explorer.
        string display = value is null ? "None" : value.Name;
        ImGui.Button($"{display}##AssetSlot_{label}", new Vector2(-1, 0));
        if (value?.Path is { Length: > 0 } hoverPath && ImGui.IsItemHovered())
            ImGui.SetTooltip(hoverPath);

        if (ImGui.IsItemClicked() && value?.Path is { Length: > 0 } assetPath)
            ExplorerTab.RevealAsset(assetPath);

        if (!ImGui.BeginDragDropTarget()) return null;
        ImGuiPayloadPtr payload = ImGui.AcceptDragDropPayload("ENGINE_ASSET_PATH");
        object? result = null;
        if (payload.NativePtr != null && payload.DataSize > 1) {
            string? path = Marshal.PtrToStringUTF8(payload.Data, (int)payload.DataSize - 1);
            if (!string.IsNullOrEmpty(path) && Assets.SupportsAssetPath(assetType, path)) {
                var method = typeof(Assets).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Single(m => m.Name == nameof(Assets.Load) && m.IsGenericMethodDefinition);
                result = method.MakeGenericMethod(assetType).Invoke(null, [path]);
            }
        }
        ImGui.EndDragDropTarget();
        return result;
    }

    public static object? DrawMember (MemberInfo member, object? value, IEnumerable<Attribute>? attributes = null) {
        return DrawLabel(member.Name, value, attributes);
    }

    public static void DrawVar<T> (string label, ref T value, IEnumerable<Attribute>? attributes = null) {
        object? result = DrawLabel(label, value, attributes);
        if (result is not null) value = (T)result;
    }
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

        /// A fraction only belongs to the slider that just submitted it; clearing it here
        /// keeps it from leaking onto the next widget drawn this frame.
        _pendingDragHandleFraction = null;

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
                    if (ImGui.ColorEdit3(label, ref rg)) result = new Vector2(rg.X, rg.Y);
                } else {
                    if (ImGui.DragFloat2(label, ref v2, step, 0, 0, "%.2f")) result = v2;
                }
                break;
            case Vector3 v3:
                if (isColor) {
                    if (ImGui.ColorEdit3(label, ref v3)) result = v3;
                    //if (ImGui.ColorPicker3(label, ref v3)) result = v3;
                } else {
                    if (ImGui.DragFloat3(label, ref v3, step, 0, 0, "%.2f")) result = v3;
                }
                break;
            case Vector4 v4:
                if (isColor) {
                    if (ImGui.ColorEdit4(label, ref v4)) result = v4;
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
                        if (drawn is not null) list[i] = drawn;
                    }
                } else {
                    if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                        for (int i = 0; i < list.Count; i++) {
                            object? entryValue = list[i];
                            object? drawn = DrawLabel($"{entryValue?.GetType().Name}[{i}]", entryValue, attributes);
                            if (drawn is not null) list[i] = drawn;
                        }
                        ImGui.TreePop();
                    }
                }
                break;
            case IDictionary dict:
                attributes = attributes?.Where(x => x.GetType() != typeof(InspectorName));
                if (isRaw) {
                    foreach (object key in dict.Keys) {
                        object? entryValue = dict[key];
                        object? drawn = DrawLabel(key.ToString()!, entryValue, attributes);
                        if (drawn is not null) dict[key] = drawn;
                    }
                } else {
                    if (ImGui.TreeNodeEx(label, ImGuiTreeNodeFlags.DefaultOpen, label)) {
                        foreach (object key in dict.Keys) {
                            object? entryValue = dict[key];
                            object? drawn = DrawLabel(key.ToString()!, entryValue, attributes);
                            if (drawn is not null) dict[key] = drawn;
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
                    /// The drawer writes uniform dictionary values directly (through the
                    /// raw Dictionary branch), bypassing Material.Set and its Dirty flag.
                    /// Snapshot around the draw and flag the material when anything moved,
                    /// otherwise Material.Apply's cache keeps the old GPU values.
                    Dictionary<string, object>? before = mat.uniforms.Count > 0
                        ? new Dictionary<string, object>(mat.uniforms) : null;
                    DrawObject(mat);
                    if (MaterialValuesChanged(mat, before)) mat.Dirty = true;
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

        /// A value widget being dragged: remember where it sits so the captured pointer can
        /// be put back over it when the drag ends (see EndDragCapture).
        if (ImGui.IsItemActive()) RememberDragItemRect();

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
        /// The knob sits where the value does; remember it so the captured pointer is put
        /// back on the knob (not the track center) when the drag ends.
        _pendingDragHandleFraction = max > min ? (value - min)/(max - min) : null;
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

        /// Never leave the OS pointer locked if the app closes mid-drag.
        EndDragCapture();
        ImGUI.Dispose();
    }

}
