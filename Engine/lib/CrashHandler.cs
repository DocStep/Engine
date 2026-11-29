using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.ExceptionServices;


/// Global exception catcher. Call CrashHandler.Init() as the first line of engine start.
public static class CrashHandler {
    static readonly object _lock = new object();
    static string _logPath = null!;
    static bool _inited;

    public static string LogPath => _logPath;

    public static void Init (string? logDir = null) {
        if (_inited) return;
        _inited = true;

        string dir = logDir ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "crash.log");

        /// Any unhandled managed exception on any thread
        AppDomain.CurrentDomain.UnhandledException += (s, e) => {
            Report("UnhandledException (terminating=" + e.IsTerminating + ")", e.ExceptionObject as Exception);
        };

        /// Faulted tasks nobody awaited
        TaskScheduler.UnobservedTaskException += (s, e) => {
            Report("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        /// Every exception at the moment it is thrown, even if later caught.
        /// Noisy, so it is off by default. Enable while hunting a silent close.
        // AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;

        AppDomain.CurrentDomain.ProcessExit += (s, e) => {
            Mark("ProcessExit, code=" + Environment.ExitCode + Environment.NewLine + Environment.StackTrace);
        };

        Mark("CrashHandler.Init");
        Console.WriteLine("Crash log: " + _logPath);
    }

    static void OnFirstChance (object? sender, FirstChanceExceptionEventArgs e) {
        Report("FirstChance", e.Exception);
    }

    /// Breadcrumb. Written and flushed to disk immediately, so after a native crash
    /// or stack overflow the last line shows how far execution got.
    public static void Mark (string text) {
        Write(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + text + Environment.NewLine);
    }

    public static void Report (string title, Exception? ex) {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("==== " + title + " @ " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " ====");
        sb.AppendLine(ex?.ToString() ?? "(no exception object)");
        sb.AppendLine();
        Write(sb.ToString());
        try {
            Console.Error.WriteLine(sb.ToString());
            Console.Error.Flush();
        } catch { }
    }

    static void Write (string text) {
        if (_logPath == null) return;
        lock (_lock) {
            try {
                /// Open, append, close every time so nothing stays in a buffer when the process dies
                File.AppendAllText(_logPath, text);
            } catch { }
        }
    }
}
