namespace Engine.Graphics.UI;

public static class PerformanceGraphStyle {

    public static readonly Vector4 Background = new(0.10f, 0.10f, 0.10f, 1f);
    public static readonly Vector4 OverlayBackground = new(0f, 0f, 0f, 0.5f);
    public static readonly Vector4 Grid = new(1f, 1f, 1f, 0.05f);
    public static readonly Vector4 Dim = new(0.62f, 0.62f, 0.62f, 1f);
    public static readonly Vector4 Fps = new(0.25f, 0.78f, 0.48f, 1f);
    /// Gameplay tick time, drawn alongside the render frame time when a cap is active.
    public static readonly Vector4 Game = new(0.92f, 0.66f, 0.28f, 1f);
    public static readonly Vector4 Gc = new(0.30f, 0.65f, 1f, 1f);

    public const float GraphHeight = 57f;
    public const float GraphTop = 38f;
    public const float GraphPadding = 8f;
    public const float SecondGraphOffset = 95f;
    public const float PanelHeight = 200f;

    public static bool ShowTotal = false;

}
