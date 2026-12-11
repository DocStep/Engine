using System.Runtime.InteropServices;
using Silk.NET.Windowing;

namespace Engine;


public static class WinLib {

    public const int message_status_time = 5000;

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;

    /// SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED
    const uint SWP_FLAGS = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020;


    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute (IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos (IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    static extern bool ShowWindow (IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow ();

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow (IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    static extern bool GetCursorPos (out NativePoint point);

    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint (NativePoint point);

    [DllImport("user32.dll")]
    static extern IntPtr GetAncestor (IntPtr hwnd, uint flags);

    private const uint GA_ROOT = 2;

    /// <summary>
    /// True when the OS cursor is physically over this window (or one of its child windows).
    /// Hovering another application that sits on top of ours leaves GLFW without mouse-move
    /// events, so the last known pointer position goes stale and the UI keeps highlighting —
    /// and reacting to — whatever was under the pointer when it left. Hit-testing the cursor
    /// against the window lets the editor drop those hover states. Non-Windows platforms
    /// report focused, i.e. keep the old behavior.
    /// </summary>
    public static bool IsCursorOverWindow (IWindow window) {
        if (!OperatingSystem.IsWindows()) return true;
        var win32 = window.Native?.Win32;
        if (win32 is null) return true;

        if (!GetCursorPos(out NativePoint point)) return true;
        IntPtr under = WindowFromPoint(point);
        if (under == IntPtr.Zero) return false;

        IntPtr hwnd = win32.Value.Hwnd;
        return under == hwnd || GetAncestor(under, GA_ROOT) == hwnd;
    }

    const int SW_SHOWNOACTIVATE = 4;
    /// SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW
    const uint SWP_SHOW_NOACTIVATE = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0040;


    /// <summary>
    /// Shows the window without giving it focus (the <c>-nofocus</c> launch flag). Silk's
    /// <c>IsVisible</c> setter goes through <c>glfwShowWindow</c>, which calls
    /// <c>ShowWindow(SW_SHOWNORMAL)</c> and activates the window — exactly what a
    /// background run must not do. The focus that was active before is restored after
    /// showing, so even the transient activation some window managers do is undone.
    /// </summary>
    public static bool ShowWithoutActivation (IWindow window) {
        if (!OperatingSystem.IsWindows()) return false;
        var win32 = window.Native?.Win32;
        if (win32 is null) return false;

        IntPtr hwnd = win32.Value.Hwnd;
        IntPtr foreground = GetForegroundWindow();

        /// SWP_SHOWWINDOW makes the window visible; NOACTIVATE keeps the focus where it is.
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_SHOW_NOACTIVATE);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        if (foreground != IntPtr.Zero && foreground != hwnd)
            SetForegroundWindow(foreground);
        return true;
    }


    public static void SetDarkTitleBar (IWindow window, bool dark = true) {
        if (!OperatingSystem.IsWindows()) return;
        var win32 = window.Native?.Win32;
        if (win32 is null) return;

        IntPtr hwnd = win32.Value.Hwnd;
        int value = dark ? 1 : 0;

        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int)) != 0) {
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref value, sizeof(int));
        }

        //SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_FLAGS);
    }

}

