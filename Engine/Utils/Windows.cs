using System.Linq;
using System.Runtime.InteropServices;
using Engine;
using Silk.NET.Core;
using StbImageSharp;
using Inputs = Engine.Input.Inputs;

namespace Engine;


public static class Windows {

    public static Silk.NET.Windowing.IWindow Window = null!;
    public static Silk.NET.Input.IInputContext Input = null!;

    /// Setting: true = borderless fullscreen (alt-tab friendly), false = exclusive fullscreen
    public static bool BorderlessFullscreen = false;

    private static bool isFullscreen;
    /// Remembers which mode was entered, so changing the setting while fullscreen still exits correctly
    private static bool enteredBorderless;
    private static Silk.NET.Maths.Vector2D<int> windowedPosition;
    private static Silk.NET.Maths.Vector2D<int> windowedSize;

    /// Size/position are applied one frame after the state change, some backends ignore them otherwise
    private static bool applyPending;
    private static Silk.NET.Maths.Vector2D<int> pendingPosition;
    private static Silk.NET.Maths.Vector2D<int> pendingSize;


    public static Silk.NET.Windowing.IWindow WindowCreate () {
        Graphics.GraphicsApi requested = Graphics.StartupGraphicsBackend.Resolve();
        /// Vulkan keeps the GLFW window on its Vulkan surface path: the engine device
        /// creates its own instance and presents through the window VkSurface instead of a
        /// GL context. (GraphicsAPI.None leaves GlfwWindow.VkSurface null.)
        options = options with {
            API = requested == Graphics.GraphicsApi.Vulkan
                ? Silk.NET.Windowing.GraphicsAPI.DefaultVulkan
                : options.API,
        };

        /// The window starts hidden and is shown once the first frame is already in the back
        /// buffer (see UpdateAlways): showing it on Load left the user staring at an empty
        /// frame, then a black one, while the renderer and the start scene initialized.
        /// ENGINE_WINDOW_EARLY=1 restores the old show-on-load behavior.
        options.IsVisible = false;
        Window = Silk.NET.Windowing.Window.Create(options);
        Window.Load += () => {
            SetWindowIcon();
            WinLib.SetDarkTitleBar(Window);
            if (Environment.GetEnvironmentVariable("ENGINE_WINDOW_EARLY") == "1") {
                _shown = true;
                if (!Engine.Instance.LaunchNoFocus || !WinLib.ShowWithoutActivation(Window))
                    Window.IsVisible = true;
            }
        };

        Silk.NET.Windowing.IMonitor monitor = Silk.NET.Windowing.Monitor.GetMainMonitor(Window);
        Silk.NET.Maths.Vector2D<int> screenSize = monitor.VideoMode.Resolution ?? new Silk.NET.Maths.Vector2D<int>(1920, 1080);
        Window.Position = new Silk.NET.Maths.Vector2D<int>((screenSize.X - options.Size.X)/2, (screenSize.Y - options.Size.Y)/2);

        Window.FocusChanged += Focus;

        Engine.Instance.de_UpdateAlways += UpdateAlways;
        return Window;
    }


    private static void SetWindowIcon () {
        string iconPath = Path.Combine(AppContext.BaseDirectory, "src", "Textures", "icon.png");
        if (!File.Exists(iconPath)) {
            Log.log($"Window icon not found: {iconPath}", LogType.warning);
            return;
        }

        using FileStream iconStream = File.OpenRead(iconPath);
        ImageResult icon = ImageResult.FromStream(iconStream, ColorComponents.RedGreenBlueAlpha);
        Window.SetWindowIcon(new[] { new RawImage(icon.Width, icon.Height, icon.Data) });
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


    private static bool _shown;
    private static int _framesUntilShow = 2;

    /// <summary>
    /// ENGINE_HIDDEN=1 never shows the window. Unattended runs (ENGINE_BENCH, ENGINE_SHOT)
    /// still render and screenshot, but nothing appears on the desktop and no focus moves —
    /// a background verification run cannot take the user's active window away.
    /// </summary>
    private static readonly bool AlwaysHidden =
        Environment.GetEnvironmentVariable("ENGINE_HIDDEN") is "1" or "true";

    private static void UpdateAlways () {
        /// Show on the second frame, i.e. after the first frame has been drawn and swapped:
        /// the user never sees an empty or black window during startup.
        if (!_shown) {
            if (AlwaysHidden) {
                _shown = true;
            } else {
                _framesUntilShow--;
                if (_framesUntilShow <= 0) {
                    _shown = true;
                    /// -nofocus shows the window without activating it (background runs); a
                    /// normal launch takes focus the way it always did.
                    bool shownQuietly = Engine.Instance.LaunchNoFocus && WinLib.ShowWithoutActivation(Window);
                    if (!shownQuietly) Window.IsVisible = true;
                }
            }
        }

/// Apply the size/position requested last frame
        if (applyPending) {
            Window.Size = pendingSize;
            Window.Position = pendingPosition;
            applyPending = false;
        }

        if (Inputs.Actions[Inputs.FullscreenToogle].pressedDown) ToggleFullscreen();

        // Exit is routed through Engine's close-request flow so the editor can confirm unsaved changes.
    }


    /// Windowed <-> fullscreen. The fullscreen type depends on BorderlessFullscreen.
    public static void ToggleFullscreen () {
        if (!isFullscreen) EnterFullscreen();
        else ExitFullscreen();
    }


    private static void EnterFullscreen () {
        /// Save the windowed state BEFORE changing anything
        windowedPosition = Window.Position;
        windowedSize = Window.Size;
        enteredBorderless = BorderlessFullscreen;

        if (enteredBorderless) {
            Silk.NET.Windowing.IMonitor monitor = Window.Monitor ?? Silk.NET.Windowing.Monitor.GetMainMonitor(Window);

            /// Bounds is the work area (no taskbar), so take the full size from the video mode
            Silk.NET.Maths.Vector2D<int> fullSize = monitor.VideoMode.Resolution ?? monitor.Bounds.Size;
            Silk.NET.Maths.Vector2D<int> origin = monitor.Bounds.Origin;

            Window.WindowState = Silk.NET.Windowing.WindowState.Normal;
            Window.WindowBorder = Silk.NET.Windowing.WindowBorder.Hidden;

            pendingPosition = origin;
            pendingSize = fullSize;
            applyPending = true;
        } else {
            Window.WindowState = Silk.NET.Windowing.WindowState.Fullscreen;
        }

        isFullscreen = true;
    }


    private static void ExitFullscreen () {
        Window.WindowState = Silk.NET.Windowing.WindowState.Normal;
        Window.WindowBorder = Silk.NET.Windowing.WindowBorder.Resizable;

        /// Restore explicitly, the backend often does not (applied next frame)
        pendingPosition = windowedPosition;
        pendingSize = windowedSize;
        applyPending = true;

        isFullscreen = false;
    }

}




