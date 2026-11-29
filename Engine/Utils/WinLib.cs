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

