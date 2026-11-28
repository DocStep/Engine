using System.Linq;
using Engine;
using Inputs = Engine.Input.Inputs;

namespace Engine;


public static class Windows {

    public static Silk.NET.Windowing.IWindow Window = null!;
    public static Silk.NET.Input.IInputContext Input = null!;


    public static Silk.NET.Windowing.IWindow WindowCreate () {
        Silk.NET.Windowing.IWindow Window = Silk.NET.Windowing.Window.Create(options);

        IEnumerable<Silk.NET.Windowing.IMonitor> monitors = Silk.NET.Windowing.Monitor.GetMonitors(Window);
        Silk.NET.Windowing.IMonitor monitor = monitors.First();
        Silk.NET.Maths.Vector2D<int> screenSize = monitor.VideoMode.Resolution ?? new Silk.NET.Maths.Vector2D<int>(1920, 1080);
        Window.Position = new Silk.NET.Maths.Vector2D<int>((screenSize.X - options.Size.X)/2, (screenSize.Y - options.Size.Y)/2);

        Window.FocusChanged += Focus;

        Engine.Instance.de_Update += Update;
        return Window;
    }

    public static Silk.NET.Windowing.WindowOptions options = Silk.NET.Windowing.WindowOptions.Default with {
        Size = new Silk.NET.Maths.Vector2D<int>(1600, 900),
        Title = "Engine",
        VSync = false,
        WindowBorder = Silk.NET.Windowing.WindowBorder.Resizable,
        /// Request OpenGL 4.0 core (default is 3.3 compatibility)
        API = new Silk.NET.Windowing.GraphicsAPI(
            Silk.NET.Windowing.ContextAPI.OpenGL,
            Silk.NET.Windowing.ContextProfile.Core,
            Silk.NET.Windowing.ContextFlags.ForwardCompatible,
            new Silk.NET.Windowing.APIVersion(4, 0)
        ),
    };



    private static void Focus (bool focused) {
        if (focused) Engine.Instance.de_Focus?.Invoke();
        else Engine.Instance.de_Unfocus?.Invoke();
    }


    private static void Update () {
        if (Inputs.Actions[Inputs.FullscreenSwitch].pressedDown) {
            Log.log("FullscreenSwitch");
            if (Windows.Window.WindowState == Silk.NET.Windowing.WindowState.Fullscreen) {
                Windows.Window.WindowState = Silk.NET.Windowing.WindowState.Normal;
            } else {
                Windows.Window.WindowState = Silk.NET.Windowing.WindowState.Fullscreen;
            }
        }

        // Exit is routed through Engine's close-request flow so the editor can confirm unsaved changes.
    }

}