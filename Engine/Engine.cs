using Engine.Input;

namespace Engine;


/// Window events
/// FixedUpdate:
///	    Inputs
///     Physics
///     Sync
/// Update
/// Render:



public class Engine : IDisposable {
    public Engine (EngineEntryPoint? entryPoint = null) {
        if (Instance is not null) throw new Exception($"{typeof(Engine)}.{nameof(Instance)} is not null");
        Instance = this;
        Init(entryPoint);
    }

    public static Engine Instance { get; private set; } = null!;

    //public Action? de_Update_Engine = null;
    //public Action? de_FixedUpdate_Engine = null;
    private static string? customSavesFolder;
    public static string savesFolder {
        get => customSavesFolder ?? Dirs.Data;
        set => customSavesFolder = value;
    }

    public Action? de_StateReset = null;
    public Action? de_Update = null;
    public Action? de_UpdateAlways = null;
    public Action? de_AfterUpdate = null;
    public Action? de_FixedUpdate = null;
    public Action? de_Render = null;
    public Action? de_LateUpdate = null;

    public Action? de_Focus = null;
    public Action? de_Unfocus = null;

    public Action? de_Closing = null;
    public Func<bool>? de_ClosingRequest = null;
    public Func<bool>? de_NavBackRequest = null;

    /// Debug
    public EngineStates EngineState = EngineStates.Loading;
    public bool debug = false;
    public double sessionTime = 0f;

    //protected EngineStatsUpdate stats = new EngineStatsUpdate();
    public EngineStats Stats = new();
    protected System.Diagnostics.Stopwatch sw_LatencyUpdate = new();
    protected System.Diagnostics.Stopwatch sw_LatencyFixedUpdate = new();
    protected System.Diagnostics.Stopwatch sw_LatencySystems = new();


    private EngineLaunchOptions launchOptions = null!;
    private bool isEditorLaunch;
    /// <summary>Pause state of the previous frame, for one-shot transition work.</summary>
    private bool wasPaused;

    /// <summary>Whether this engine was started in editor mode.</summary>
    public bool IsEditor => isEditorLaunch;

    /// <summary>
    /// Started with <c>-nofocus</c>: the window is shown without becoming the active window,
    /// so a background run (build, screenshot, long benchmark) never steals focus.
    /// </summary>
    public bool LaunchNoFocus => launchOptions.NoFocus;

    /// <summary>Configured frame cap in frames per second; 0 = uncapped.</summary>
    private static double fpsMax;
    /// <summary>The active frame cap (0 = uncapped).</summary>
    public static double FPSMax => fpsMax;

    /// <summary>Editor mode: real time not yet simulated because of the gameplay cap.</summary>
    private double gameplayPool;
    private readonly System.Diagnostics.Stopwatch sw_FramePacing = System.Diagnostics.Stopwatch.StartNew();

    private void Init (EngineEntryPoint? entryPoint) {
        string[] commandLineArguments = Environment.GetCommandLineArgs();
        string[] arguments = entryPoint?.Arguments ?? (commandLineArguments.Length > 1 ? commandLineArguments[1..] : Array.Empty<string>());
        launchOptions = EngineLaunchOptions.Parse(arguments);
        Dirs.InitializeProjectRoot(launchOptions.ProjectRoot);
        isEditorLaunch = launchOptions.IsEditor || entryPoint?.Editor == true;
        ArgsUtils.Init(launchOptions.Arguments);
        if (isEditorLaunch) ArgsUtils.isEditor = true;
        /// -vulkan / -opengl override the persisted Graphics-tab choice for this launch only.
        Graphics.StartupGraphicsBackend.CommandLineOverride = launchOptions.Vulkan ? Graphics.GraphicsApi.Vulkan
            : launchOptions.OpenGL ? Graphics.GraphicsApi.OpenGL
            : null;
        /// The backend policy needs both: the editor UI is OpenGL-only, and a packaged build
        /// defaults to Vulkan (see StartupGraphicsBackend.Resolve, called on window creation).
        Graphics.StartupGraphicsBackend.EditorLaunch = isEditorLaunch;
        Graphics.StartupGraphicsBackend.Packaged = entryPoint?.Packaged == true;
        Graphics.Constants.drawMaterialsGrid = launchOptions.EngineMaterialGrid;

        CrashHandler.Init();
        ThreadUtils.Init();
        /// 1 ms system timer, so the frame cap can actually hit its deadline instead of
        /// overshooting by the default ~15.6 ms tick (Thread.Sleep granularity).
        if (OperatingSystem.IsWindows()) timeBeginPeriod(1);
        Log.Init();
        /// A debugger switches the JIT to debuggable code and routes console output through
        /// the IDE, which can slow startup and frame rate several-fold. One line here saves
        /// the "the engine is slow when launched from Visual Studio" investigation.
        if (System.Diagnostics.Debugger.IsAttached)
            Log.log("Debugger attached: managed code runs unoptimized. Use Start Without Debugging (Ctrl+F5) or a Release build to measure real performance.", LogType.warning);
        Log.log($"========== Run ==========", LogType.system);
        Log.log($"===== Utils Layer =====", LogType.system);
        Time.Init();
        //CrashHandlers.Init();

        //Reflection.CreateSingleton();
        Json.Init();

        Log.log($"[{Time.CurrentTime}]");

        Inputs.OverrideActions(DataEngine.InputsData);

        Inputs.KeysInit();

        //ReflectionActionScripts.CreateSingleton();

        Windows.Window = Windows.WindowCreate();
        Windows.Window.Load += () => OnLoad(entryPoint);
        Windows.Window.Update += OnUpdate;
        Windows.Window.Closing += OnClosing;
    }
    public void Run () {
        Silk.NET.Windowing.WindowExtensions.Run(Windows.Window);
    }

    private void OnLoad (EngineEntryPoint? entryPoint) {
        Windows.Input = Silk.NET.Input.InputWindowExtensions.CreateInput(Windows.Window);
        WindowInput.Init(Windows.Input);

        Log.log($"===== Systems Layer =====", LogType.system);

        Type? rendererType = isEditorLaunch
            ? entryPoint?.EditorRenderer ?? entryPoint?.Renderer
            : entryPoint?.Renderer;
        rendererType ??= typeof(Graphics.Renderer);
        if (Activator.CreateInstance(rendererType) is not Graphics.Renderer)
            throw new Exception("Renderer is null");

        Physics.CreateSingleton();
        ComponentsManager.CreateSingleton();
        SceneManager.CreateSingleton();
        Audio.AudioManager.EnsureCreated();

        Log.log($"===== Hook Layer =====", LogType.system);

        if (isEditorLaunch) entryPoint?.OnEditorLoad?.Invoke();
        entryPoint?.OnLoad?.Invoke();
        if (SceneManager.Instance.Scenes.Count == 0) LoadStartScene();
        ReflectionActionScripts.CreateSingleton();

        EngineState = isEditorLaunch ? EngineStates.Paused : EngineStates.Ready;
        Log.log($"========== Init Finish ==========", LogType.system);

        //Engine.SetFPSMax(144);
    }

    private void LoadStartScene () {
        if (string.IsNullOrWhiteSpace(launchOptions.ScenePath)) {
            new Scene() { Name = "Empty Scene" };
            return;
        }

        string scenePath;
        if (Path.IsPathRooted(launchOptions.ScenePath)) {
            scenePath = Path.HasExtension(launchOptions.ScenePath)
                ? launchOptions.ScenePath : launchOptions.ScenePath + ".json";
        } else if (!launchOptions.ScenePath.Contains(Path.DirectorySeparatorChar)
                && !launchOptions.ScenePath.Contains(Path.AltDirectorySeparatorChar)) {
            scenePath = Path.Combine(Dirs.Scenes, Path.GetFileNameWithoutExtension(launchOptions.ScenePath) + ".json");
        } else {
            string relativeScenePath = Path.HasExtension(launchOptions.ScenePath)
                ? launchOptions.ScenePath
                : launchOptions.ScenePath + ".json";
            string projectScenePath = Path.Combine(Dirs.ProjectRoot, relativeScenePath);
            scenePath = File.Exists(projectScenePath)
                ? projectScenePath
                : Path.Combine(Dirs.Root, relativeScenePath);
        }

        if (Scene.Load(scenePath) is null) {
            Log.log($"Start scene not found: {scenePath}. Creating an empty scene.", LogType.warning);
            new Scene() { Name = "Empty Scene" };
        }
    }

    //Audio.AudioManager audio;
    //Audio.AudioClip step;

    private void OnUpdate (double dt) {
        de_StateReset?.Invoke();
        sw_LatencyUpdate.Restart();

        WindowInput.Update();
        Inputs.Update();
        Stats.LatencyInput = (float)sw_LatencyUpdate.Elapsed.TotalMilliseconds;

        /// In the editor, Escape first takes the pointer back from the game instead of
        /// asking to quit. The scene's camera locks the mouse; releasing it lets the user
        /// move between the editor panels (Unity does the same). Clicking the game view
        /// hands the pointer back.
        bool releasedPointer = false;
        if (isEditorLaunch && !Inputs.isMouseVisible
            && (Inputs.Actions[Inputs.NavBack].pressedDown || Inputs.Actions[Inputs.Exit].pressedDown)) {
            Inputs.MouseShow();
            releasedPointer = true;
        }

        /// Playing with a free pointer means the game does not own the editor: Escape is
        /// only the release gesture, never a quit request (Unity behavior).
        bool editorPlayHasFreePointer = isEditorLaunch
            && EngineState == EngineStates.Ready
            && Inputs.isMouseVisible;

        if (!releasedPointer && !editorPlayHasFreePointer
            && (Inputs.Actions[Inputs.NavBack].pressedDown || Inputs.Actions[Inputs.Exit].pressedDown)
            && de_NavBackRequest?.Invoke() != false)
            RequestClose();

        if (Inputs.Actions[Inputs.Ctrl].pressed && Inputs.Actions[Inputs.EditorPause].pressedDown) {
            if (EngineState != EngineStates.Paused) EngineState = EngineStates.Paused;
            else if (EngineState == EngineStates.Paused) EngineState = EngineStates.Ready;
        }

        Time.isPaused = EngineState == EngineStates.Paused;
        Audio.AudioManager.Instance?.SetPaused(Time.isPaused);

        /// Editing while paused needs a pointer. The pause may have come from the toolbar
        /// button or a shortcut rather than from gameplay, so release it on the transition
        /// only — doing it every frame fought the viewport camera, which hides the pointer
        /// while orbiting, panning or dragging and left the cursor flickering.
        if (isEditorLaunch && Time.isPaused && !wasPaused && !Inputs.isMouseVisible)
            Inputs.MouseShow();

        /// Entering play never grabs the pointer either: clicking the game view does
        /// that. Starting the game keeps the editor usable, like hovering Unity's Game view.
        if (isEditorLaunch && wasPaused && EngineState == EngineStates.Ready)
            Inputs.MouseShow();
        wasPaused = Time.isPaused;

        /// Time advances by the simulated delta, not the raw frame delta: with a game
        /// cap the editor may render several frames per gameplay tick.
        double gameplayDelta = ResolveGameplayDelta(dt);
        Time.Update(dt, gameplayDelta);

        if (EngineState == EngineStates.Ready && 0d < gameplayDelta) {
            Time.accumulator += Time.deltaTime;

            Update();
            /// A frame after a hitch, breakpoint or slow load can accumulate seconds of time.
            /// Running every pending fixed step in that one frame multiplies the stall (the
            /// classic fixed-step spiral of death), so cap the catch-up and drop the surplus.
            const int maxFixedStepsPerFrame = 8;
            for (int step = 0; Time.fixedDeltaTime <= Time.accumulator && step < maxFixedStepsPerFrame; step++) {
                Time.FixedUpdateStep();
                FixedUpdate();
                Time.accumulator -= Time.fixedDeltaTime;
            }
            if (Time.fixedDeltaTime <= Time.accumulator) Time.accumulator = 0d;
        } else {
            /// Paused, or a capped frame that skipped gameplay. Editor-side work
            /// (camera, ImGui frame, always-update scripts) still runs every frame.
            de_UpdateAlways?.Invoke();
        }

        Stats.LatencyAlways = (float)sw_LatencyUpdate.Elapsed.TotalMilliseconds;
        F3_Log();
        Stats.LatencyF3 = (float)sw_LatencyUpdate.Elapsed.TotalMilliseconds;

        Stats.LatencyToRender = (float)sw_LatencyUpdate.Elapsed.TotalMilliseconds;
        de_Render?.Invoke();
        LogFrameEnd();

        de_LateUpdate?.Invoke();
        Stats.LatencyLate = (float)sw_LatencyUpdate.Elapsed.TotalMilliseconds;

        Bench.Frame(dt);

        WaitForFramePacing();
    }

    /// <summary>
    /// How much time this frame should simulate. Standalone builds sleep in
    /// <see cref="WaitForFramePacing"/>, so the raw frame delta is the tick delta. The
    /// editor never sleeps; the cap is applied by only running gameplay when a tick is
    /// due, which keeps the editor UI responsive even at a 1 FPS game cap.
    /// </summary>
    private double ResolveGameplayDelta (double dt) {
        if (EngineState != EngineStates.Ready || !isEditorLaunch || fpsMax <= 0d) {
            /// Never carry time across a pause or an uncapped change.
            gameplayPool = 0d;
            return EngineState == EngineStates.Ready ? dt : 0d;
        }

        gameplayPool += dt;
        double period = 1d/fpsMax;
        if (gameplayPool < period) return 0d;

        /// Carry the whole pool so game time tracks wall time at any render rate.
        double delta = gameplayPool;
        gameplayPool = 0d;
        return delta;
    }

    /// <summary>Holds the end of the frame until the configured cap is reached.</summary>
    private void WaitForFramePacing () {
        /// The editor must never wait on the game cap.
        if (isEditorLaunch || fpsMax <= 0d) {
            sw_FramePacing.Restart();
            return;
        }

        double remaining = 1d/fpsMax - sw_FramePacing.Elapsed.TotalSeconds;
        if (0d < remaining) PreciseSleep(remaining);
        sw_FramePacing.Restart();
    }

    /// <summary>
    /// Sleeps for the bulk of the wait, then spins to the deadline: Thread.Sleep can
    /// overshoot by a timer tick, which at high caps is several whole frames.
    /// </summary>
    private static void PreciseSleep (double seconds) {
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(seconds*System.Diagnostics.Stopwatch.Frequency);

        const double spinSeconds = 0.0015d;
        double sleepSeconds = seconds - spinSeconds;
        if (0d < sleepSeconds) System.Threading.Thread.Sleep((int)(sleepSeconds*1000d));

        while (System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
            System.Threading.Thread.SpinWait(64);
    }

    void LogFrameEnd () {
        Stats.LatencyFull = (float)sw_LatencyUpdate.Elapsed.TotalMilliseconds;
        Stats.LatencyRender = Graphics.Renderer.Instance.Stats.Latency;
    }

    private void Update () {
        ComponentsManager.Instance.Update();

        de_Update?.Invoke();
        ReflectionActionScripts.Instance?.de_Actions_Update?.Invoke();
        de_UpdateAlways?.Invoke();

        //if (Renderer.Instance.Camera is not null) {
        //    Transform tr = Renderer.Instance.Camera.gameObject.Transform;
        //    audio.UpdateListener(Renderer.Instance.Camera.CameraPos, Vector3.UnitZ, Vector3.UnitY);
        //}

        de_AfterUpdate?.Invoke();

        Stats.LatencyUpdate = (float)sw_LatencyUpdate.Elapsed.TotalMilliseconds;
    }
    private void FixedUpdate () {
        sw_LatencyFixedUpdate.Restart();

        DataEngine.global_audio_Mult = 1f;

        sw_LatencySystems.Restart();
        Physics.Instance.FixedUpdate();
        Stats.LatencyPhysics = (float)sw_LatencySystems.Elapsed.TotalMilliseconds;

        sw_LatencySystems.Restart();
        ComponentsManager.Instance.FixedUpdate();
        Stats.LatencyComponents = (float)sw_LatencySystems.Elapsed.TotalMilliseconds;

        de_FixedUpdate?.Invoke();
        ReflectionActionScripts.Instance?.de_Actions_FixedUpdate?.Invoke();

        Stats.LatencyFixedUpdate = (float)sw_LatencyFixedUpdate.Elapsed.TotalMilliseconds;
    }


    /// <summary>Frame cap in frames per second; 0 (or less) means no cap.</summary>
    public static void SetFPSMax (double value) {
        fpsMax = value < 0d ? 0d : value;
        /// Pacing is done in Engine.OnUpdate, deliberately not by Silk's limiter: the
        /// editor has to keep rendering while gameplay is throttled.
        if (Windows.Window is not null)
            Windows.Window.FramesPerSecond = 0d;
    }


    void F3_Log () {
        Graphics.UI.TextRenderer.AddText($"Time: {Time.time:F2}");
        Graphics.UI.TextRenderer.AddText($"FPS: {Time.FPS}");
        Graphics.UI.TextRenderer.AddText($"ms: {Time.deltaTime*1000:F3}");
        Graphics.UI.TextRenderer.AddText($"Components: {ComponentsManager.Instance.componentsCount}");
        Graphics.UI.TextRenderer.AddText($"SceneSize: {Graphics.Renderer.Instance.Stats.SceneSize}");
        Graphics.UI.TextRenderer.AddText($"MousePos: {Inputs.MousePos}");
        Graphics.UI.TextRenderer.AddText($"MousePos_Window: {Inputs.MousePos_Window}");
        Graphics.UI.TextRenderer.AddText($"isMouseOver: {Inputs.isMouseOver}");
        Graphics.UI.TextRenderer.AddText($"isMouseOver_Window: {Inputs.isMouseOver_Window}");
    }


    /*private void OnKeyDown (IKeyboard keyboard, Key key, int scancode) {
        if (key == Key.Escape) {
            Window.Close();
        }
    }*/

    private void RequestClose () {
        if (de_ClosingRequest?.Invoke() == false) return;
        Windows.Window.Close();
    }

    private void OnClosing () {
        if (de_ClosingRequest?.Invoke() == false) {
            Windows.Window.IsClosing = false;
            return;
        }

        de_Closing?.Invoke();
        Console.ResetColor();
    }

    /// <summary>1 ms timer resolution — needed for a precise frame cap on Windows.</summary>
    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint timeBeginPeriod (uint uMilliseconds);
    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint timeEndPeriod (uint uMilliseconds);

    public void Dispose () {
        if (OperatingSystem.IsWindows()) timeEndPeriod(1);
        Audio.AudioManager.Instance?.Shutdown();
        Windows.Window?.Dispose();
    }

}
