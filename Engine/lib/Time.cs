using System.Diagnostics;

namespace Engine;


public static class Time {

    public static void Init () {
        startTick = Stopwatch.GetTimestamp();
        startTime = DateTime.UtcNow;
    }

    [Hide] static long startTick;
    [Hide] static DateTime startTime;
    [Hide] public static double accumulator = 0d;

    [Hide] public const string TimeFormat = "HH:mm:ss.ff";


    /// --- Pause / scale control ---
    public static bool isPaused = false;
    public static double timeScale = 1d;

    /// <summary>
    /// Rendered frames per second (smoothed real frame time). In the editor this is the
    /// viewport/UI rate, which deliberately ignores the gameplay cap.
    /// </summary>
    [Readonly] public static int FPS =>
        0d < _smoothedDeltaTime ? (int)Math.Round(1d/_smoothedDeltaTime) : 0;

    /// <summary>
    /// Gameplay ticks per second. With a frame cap the editor may render several frames
    /// per simulated tick, so this can be lower than <see cref="FPS"/> by design.
    /// </summary>
    [Readonly] public static int GameFPS =>
        0d < _smoothedGameDeltaTime ? (int)Math.Round(1d/_smoothedGameDeltaTime) : 0;


    /// --- Game time: stops/scales with isPaused / timeScale ---
    [Hide] private static double _time = 0d;
    [Separator][InspectorName("Time")]
    public static double time {
        get => _time;
        internal set => _time = value;
    }

    [Hide] private static double _deltaTime;
    [InspectorName("DeltaTime")] 
    public static double deltaTime {
        get => _deltaTime;
        internal set => _deltaTime = value;
    }

    [Hide] private static double _fixedDeltaTime = 1d/50d;
    [InspectorName("FixedDeltaTime")]
    public static double fixedDeltaTime {
        get => _fixedDeltaTime;
        internal set => SetFixedDeltaTime(value);
    }

    /// --- Fixed-step time: advances once per FixedUpdate call ---
    [Hide] private static double _fixedTime = 0d;
    [Separator, InspectorName("FixedTime")]
    public static double fixedTime {
        get => _fixedTime;
        internal set => _fixedTime = value;
    }
    [Hide] private static long _fixedFrameCount = 0;
    [Hide] public static long fixedFrameCount {
        get => _fixedFrameCount;
        internal set => _fixedFrameCount = value;
    }

    /// --- Real time: never stops, drives the engine loop, editor UI, etc. ---
    [Hide] private static double _unscaledTime = 0d;
    [Separator, InspectorName("UnscaledTime")]
    public static double unscaledTime {
        get => _unscaledTime;
        internal set => _unscaledTime = value;
    }
    [Hide] private static double _unscaledDeltaTime;
    [InspectorName("UnscaledDeltaTime")]
    public static double unscaledDeltaTime {
        get => _unscaledDeltaTime;
        internal set => _unscaledDeltaTime = value;
    }
    [Hide] private static double _smoothedDeltaTime;

    /// <summary>Delta of the last gameplay tick; zero on frames where the cap skipped it.</summary>
    [Hide] private static double _gameDeltaTime;
    [InspectorName("GameDeltaTime")]
    public static double gameDeltaTime {
        get => _gameDeltaTime;
        internal set => _gameDeltaTime = value;
    }
    [Hide] private static double _smoothedGameDeltaTime;

    
    [Separator, Readonly]
    public static string CurrentTime {
        get {
            DateTime now = DateTime.Now;
            return now.ToString(TimeFormat);
        }
    }
    [Readonly]
    public static string CurrentTimeLog {
        get {
            DateTime now = DateTime.UtcNow;
            return now.ToString(TimeFormat);
        }
    }


    /// <summary>
    /// Called once per frame by the engine loop.
    /// <paramref name="rawDeltaTime"/> is the real frame time; <paramref name="gameplayDeltaTime"/>
    /// is the time to simulate this frame, which is zero when a frame cap skips gameplay.
    /// </summary>
    internal static void Update (double rawDeltaTime, double gameplayDeltaTime) {
        /// Exponential average: single-frame hitches would otherwise make the FPS readout jump
        _smoothedDeltaTime = _smoothedDeltaTime <= 0d
            ? rawDeltaTime
            : _smoothedDeltaTime*0.9d + rawDeltaTime*0.1d;

        unscaledDeltaTime = rawDeltaTime;
        unscaledTime += rawDeltaTime;

        /// Only sample real ticks, otherwise skipped frames would drag the average to 0.
        if (0d < gameplayDeltaTime) {
            _smoothedGameDeltaTime = _smoothedGameDeltaTime <= 0d
                ? gameplayDeltaTime
                : _smoothedGameDeltaTime*0.9d + gameplayDeltaTime*0.1d;
        }
        _gameDeltaTime = gameplayDeltaTime;

        double scale = isPaused ? 0d : timeScale;
        deltaTime = gameplayDeltaTime * scale;
        time += deltaTime;
    }

    /// --- Called once per fixed step by the engine loop ---
    internal static void FixedUpdateStep () {
        fixedTime += fixedDeltaTime;
        fixedFrameCount++;
    }

    public static void SetFixedDeltaTime (double value) {
        const double minValue = 0.01d;
        if (value < minValue) value = minValue;
        _fixedDeltaTime = value;
        Log.log(_fixedDeltaTime);
    }

}