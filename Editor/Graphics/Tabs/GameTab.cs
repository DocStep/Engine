using ImGuiNET;
using Engine.Graphics;
using Engine.Input;

namespace Editor.Graphics;


/// <summary>
/// Shows the scene from the game camera (Camera.Main) — what the player would see.
/// Rendering is driven by RendererEditor, which only runs the second view while this tab is open.
/// The view is rendered at a dynamic resolution that fits the tab but keeps the game's
/// aspect ratio (letterboxed), so it never stretches.
/// </summary>
public class GameTab : IEditorTab {

    private static GameTab? _instance;
    private static bool _wantsRender;

    /// <summary>Pixel size the game view should render at; consumed by RendererEditor next frame.</summary>
    public static Vector2 RenderSize { get; private set; }
    /// <summary>Pixel size of the texture currently in the game stack (last actual render).</summary>
    private static Vector2 _renderedSize;

    public GameTab () {
        _instance = this;
    }

    public string Name { get; set; } = "Game";
    public bool isActive { get; set; } = true;

    /// <summary>True while the tab is visible and open, so RendererEditor should render the game view.</summary>
    public static bool WantsGameView => _instance is not null && _instance.isActive && _wantsRender;

    /// <summary>Called by RendererEditor after a successful render, so the image matches the texture.</summary>
    internal static void OnRendered (Vector2 size) => _renderedSize = size;

    public void Draw () {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        bool visible = ImGui.Begin(Name, EditorTabs.TabWindowFlags);
        /// Pop before any popup: style vars are global, and a zero-padding context menu is unreadable
        ImGui.PopStyleVar();

        EditorUI.DrawTabContext(this);

        /// A docked tab that isn't the selected one in its node is hidden and Begin
        /// returns false — that's the case where a second full scene pass must not run.
        /// While the tab is actually shown it keeps updating, like a game view should.
        _wantsRender = visible;

        if (!visible) {
            ImGui.End();
            return;
        }

        Camera? camera = Engine.Graphics.Camera.Main;
        RendererEditor? renderer = Renderer.Instance as RendererEditor;

        if (camera is null || renderer is null) {
            ImGui.TextDisabled(camera is null ? "There is no camera in the scene." : "Game view is only available in the editor.");
            ImGui.End();
            return;
        }

        Vector2 avail = ImGui.GetContentRegionAvail();
        if (0f < avail.X && 0f < avail.Y) {
            /// Dynamic resolution: the target adapts to the panel, the aspect does not
            Vector2 fitted = FitAspect(avail, GameAspect());
            RenderSize = fitted;

            /// Draw the texture at the size it was actually rendered at (no stretching);
            /// fall back to the fitted size once the panel outgrew it, and to a plain
            /// black rect before the first render.
            Vector2 imageSize = _renderedSize.X >= 1f && _renderedSize.Y >= 1f
                ? (_renderedSize.X <= avail.X && _renderedSize.Y <= avail.Y ? _renderedSize : fitted)
                : fitted;

            Vector2 cursor = ImGui.GetCursorScreenPos();
            Vector2 offset = new Vector2((avail.X - imageSize.X)*0.5f, (avail.Y - imageSize.Y)*0.5f);
            ImGui.SetCursorScreenPos(cursor + offset);

            if (_renderedSize.X >= 1f && _renderedSize.Y >= 1f) {
                ImGui.Image((IntPtr)renderer.GameViewTexture, imageSize, new Vector2(0, 1), new Vector2(1, 0));
                /// Escape releases the pointer in the editor (Unity-style). Clicking the game
                /// view gives it back: the game gets its input and the editor panels lose it.
                /// Gameplay is blocked while the pointer is visible, so the click also locks
                /// the pointer — that is what "focus" means for the running game.
                if (ImGui.IsItemClicked() && Engine.Engine.Instance.EngineState == EngineStates.Ready) {
                    EditorUI.SetGameplayFocus(true);
                    Inputs.MouseHide();
                }
            } else {
                ImGui.GetWindowDrawList().AddRectFilled(cursor + offset, cursor + offset + imageSize,
                    ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 1)));
            }

            /// A left click anywhere in the Game panel — the letterbox included — hands the
            /// running game its input back. Gating this on the image item made clicks land
            /// only on the exact texture rect (and not at all while the first frame rendered).
            if (Engine.Engine.Instance.EngineState == EngineStates.Ready
                && ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows)
                && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) {
                EditorUI.SetGameplayFocus(true);
                Inputs.MouseHide();
            }
        }

        ImGui.End();
    }

    /// <summary>The game's aspect ratio: what the game camera renders to in a normal window.</summary>
    private static float GameAspect () {
        int w = Windows.Window.Size.X;
        int h = Windows.Window.Size.Y;
        return 0 < w && 0 < h ? w/(float)h : 16f/9f;
    }

    /// <summary>Largest aspect-correct rect that fits in <paramref name="avail"/>, in whole pixels.</summary>
    private static Vector2 FitAspect (Vector2 avail, float aspect) {
        float w = avail.X;
        float h = w/aspect;
        if (h > avail.Y) {
            h = avail.Y;
            w = h*aspect;
        }
        return new Vector2(MathF.Max(1f, MathF.Floor(w)), MathF.Max(1f, MathF.Floor(h)));
    }
}
