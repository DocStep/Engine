using ImGuiNET;
using Engine.Graphics.UI;

namespace Editor.Graphics;


public class EngineInfoTab : IEditorTab {

    public string Name { get; set; } = "Engine Info";
    public bool isActive { get; set; } = true;

    private static readonly string FpsGraphicId = "##FpsGraphic";

    private readonly PerformanceGraphSeries _fpsGraph = new(1000);
    /// <summary>Gameplay tick frame time; same window as <see cref="_fpsGraph"/>.</summary>
    private readonly PerformanceGraphSeries _gameGraph = new(1000);
    const long GBBytes = 1L << 30;
    const long MBBytes = 1L << 20;
    //const long KBBytes = 1L << 10;

    private readonly PerformanceGraphSeries _gcGraph = new(1000);
    private long _lastFrameTotalBytes = 0;


    public void Draw () {
        ImGui.Begin(Name, EditorTabs.TabWindowFlags);
        ImGui.BeginDisabled();

        EditorUI.DrawTabContext(this);

        DrawGraphics();

        EditorUI.DrawObject(Engine.Engine.Instance.Stats);
        if (SceneManager.ActiveScene is not null) {
            int count = SceneManager.ActiveScene.GameObjects.Count;
            EditorUI.DrawVar("GameObjects", ref count);
        }

        long totalBytes = GC.GetTotalAllocatedBytes();
        long gbRemainder = totalBytes % GBBytes;
        long mbRemainder = gbRemainder % MBBytes;
        //float gcGB = (float)totalBytes / GBBytes; // Total size expressed in GB (e.g., 1.5 GB)
        float gcMB = (float)gbRemainder / MBBytes; // Leftover MBs after subtracting full GBs
        //float gcKB = (float)mbRemainder / KBBytes; // Leftover KBs after subtracting full MBs
        //EditorUI.DrawVar("GC.Alloc (GB)", ref gcGB);
        EditorUI.DrawVar("GC.Alloc (MB)", ref gcMB);
        //EditorUI.DrawVar("GC.Alloc (KB)", ref gcKB);

        ImGui.EndDisabled();
        ImGui.End();
    }

    private void DrawGraphics () {
        // --- 1. DATA SAMPLING (FPS & GC) ---
        float fps = Time.FPS;
        float frameMs = (float)(Time.unscaledDeltaTime * 1000d);
        if (float.IsNaN(frameMs) || float.IsInfinity(frameMs)) frameMs = 0f;

        _fpsGraph.Add(frameMs);

        /// Gameplay ticks are the frames the game cap actually applies to; in the
        /// editor the render rate can be much higher than this by design.
        int gameFps = Time.GameFPS;
        float gameFrameMs = gameFps > 0 ? 1000f/gameFps : 0f;
        _gameGraph.Add(gameFrameMs);

        double capFps = Engine.Engine.FPSMax;
        float capFrameMs = capFps > 0d ? (float)(1000d/capFps) : 0f;

        // Calculate memory allocated specifically during this frame
        long totalBytes = GC.GetAllocatedBytesForCurrentThread();
        long allocatedThisFrame = 0;
        if (_lastFrameTotalBytes != 0 && totalBytes >= _lastFrameTotalBytes) {
            allocatedThisFrame = totalBytes - _lastFrameTotalBytes;
        }
        _lastFrameTotalBytes = totalBytes;

        // Convert delta allocation to Megabytes
        float gcMbThisFrame = (float)allocatedThisFrame / (1L << 20);
        float currentTotalMb = (float)totalBytes / (1L << 20);

        _gcGraph.Add(gcMbThisFrame);


        // --- 2. LAYOUT & UI BOUNDS ---
        Vector2 avail = ImGui.GetContentRegionAvail();
        Vector2 containerSize = new Vector2(MathF.Max(150f, avail.X), PerformanceGraphStyle.PanelHeight);
        Vector2 origin = ImGui.GetCursorScreenPos();

        ImGui.InvisibleButton(FpsGraphicId, containerSize);

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        Vector2 containerMax = origin + containerSize;
        Vector2 pad = new Vector2(PerformanceGraphStyle.GraphPadding, 10f);

        // Shared styling colors
        uint bg = ImGui.GetColorU32(PerformanceGraphStyle.Background);
        uint grid = ImGui.GetColorU32(PerformanceGraphStyle.Grid);
        uint dim = ImGui.GetColorU32(PerformanceGraphStyle.Dim);
        uint fpsColor = fps >= 55f ? ImGui.GetColorU32(PerformanceGraphStyle.Fps) :
                        fps >= 30f ? ImGui.GetColorU32(new Vector4(0.95f, 0.72f, 0.28f, 1f)) :
                                     ImGui.GetColorU32(new Vector4(0.95f, 0.32f, 0.30f, 1f));
        uint gameColor = ImGui.GetColorU32(PerformanceGraphStyle.Game);
        uint capColor = ImGui.GetColorU32(PerformanceGraphStyle.Dim);
        uint gcColor = ImGui.GetColorU32(PerformanceGraphStyle.Gc);

        // Draw background bounding box
        draw.AddRectFilled(origin, containerMax, bg, 4f);


        /// Graph 1: FPS
        Vector2 fpsGraphMin = origin + new Vector2(PerformanceGraphStyle.GraphPadding, PerformanceGraphStyle.GraphTop);
        Vector2 fpsGraphMax = origin + new Vector2(containerSize.X - PerformanceGraphStyle.GraphPadding, 95f);

        draw.AddText(origin + pad, fpsColor, $"{fps:0} FPS");
        draw.AddText(origin + new Vector2(75f, 10f), dim, $"{frameMs:0.0} ms");
        if (0 < gameFps)
            draw.AddText(origin + new Vector2(150f, 10f), gameColor, $"Game {gameFps} FPS · {gameFrameMs:0.0} ms");
        if (0f < capFrameMs)
            draw.AddText(origin + new Vector2(150f, 22f), dim, $"cap {capFps:0} FPS");

        float maxFrameMs = 33.3f;
        int fpsSampleCount = _fpsGraph.Count;
        maxFrameMs = MathF.Max(_fpsGraph.Max(maxFrameMs), _gameGraph.Max(maxFrameMs));
        /// Keep the cap line on-screen when the cap is lower than the current worst frame.
        if (0f < capFrameMs) maxFrameMs = MathF.Max(maxFrameMs, capFrameMs);
        maxFrameMs = MathF.Ceiling(maxFrameMs / 10f) * 10f;

        // Grid lines for FPS
        for (int i = 0; i <= 3; i++) {
            float y = fpsGraphMin.Y + (fpsGraphMax.Y - fpsGraphMin.Y) * i / 3f;
            draw.AddLine(new Vector2(fpsGraphMin.X, y), new Vector2(fpsGraphMax.X, y), grid);
        }

        if (1 < fpsSampleCount) {
            Vector2 prev = Vector2.Zero;
            for (int i = 0; i < fpsSampleCount; i++) {
                float normalized = Math.Clamp(_fpsGraph.Get(i) / maxFrameMs, 0f, 1f);
                float x = fpsGraphMin.X + (fpsGraphMax.X - fpsGraphMin.X) * i / (fpsSampleCount - 1);
                float y = fpsGraphMax.Y - (fpsGraphMax.Y - fpsGraphMin.Y) * normalized;
                Vector2 current = new Vector2(x, y);
                if (0 < i) draw.AddLine(prev, current, fpsColor, 1f);
                prev = current;
            }
        }

        /// Gameplay tick time — flat at the cap while the render line runs higher.
        if (1 < fpsSampleCount) {
            bool hasPrev = false;
            Vector2 prev = Vector2.Zero;
            for (int i = 0; i < fpsSampleCount; i++) {
                float sample = _gameGraph.Get(i);
                if (sample <= 0f) {
                    hasPrev = false;
                    continue;
                }
                float normalized = Math.Clamp(sample / maxFrameMs, 0f, 1f);
                float x = fpsGraphMin.X + (fpsGraphMax.X - fpsGraphMin.X) * i / (fpsSampleCount - 1);
                float y = fpsGraphMax.Y - (fpsGraphMax.Y - fpsGraphMin.Y) * normalized;
                Vector2 current = new Vector2(x, y);
                if (hasPrev) draw.AddLine(prev, current, gameColor, 1f);
                prev = current;
                hasPrev = true;
            }
        }

        /// Dashed line where the cap sits on the frame-time axis.
        if (0f < capFrameMs && capFrameMs <= maxFrameMs) {
            float capNormalized = capFrameMs / maxFrameMs;
            float capY = fpsGraphMax.Y - (fpsGraphMax.Y - fpsGraphMin.Y) * capNormalized;
            for (float x = fpsGraphMin.X; x < fpsGraphMax.X; x += 8f)
                draw.AddLine(new Vector2(x, capY), new Vector2(MathF.Min(x + 4f, fpsGraphMax.X), capY), capColor);
        }

        draw.AddText(new Vector2(fpsGraphMax.X - 54f, fpsGraphMin.Y - 26f), dim, $"{maxFrameMs:0} ms");

        /// Graph 2: GC
        Vector2 gcOrigin = origin + new Vector2(0f, PerformanceGraphStyle.SecondGraphOffset);
        Vector2 gcGraphMin = gcOrigin + new Vector2(PerformanceGraphStyle.GraphPadding, PerformanceGraphStyle.GraphTop);
        Vector2 gcGraphMax = gcOrigin + new Vector2(containerSize.X - PerformanceGraphStyle.GraphPadding, 95f);

        draw.AddText(gcOrigin + pad, gcColor, "GC");
        draw.AddText(gcOrigin + new Vector2(85f, 10f), dim, $"{gcMbThisFrame:0.00} MB");
        if (PerformanceGraphStyle.ShowTotal) 
            draw.AddText(gcOrigin + new Vector2(200f, 10f), dim, $"Total: {currentTotalMb:0.0} MB");

        // Dynamic scale matching spikes in your allocations
        float maxGcMb = 0.5f; // Baseline 0.5 MB max window range
        int gcSampleCount = _gcGraph.Count;
        maxGcMb = _gcGraph.Max(maxGcMb);
        maxGcMb = MathF.Ceiling(maxGcMb * 10f) / 10f; // Round upwards smoothly

        // Grid lines for GC
        for (int i = 0; i <= 3; i++) {
            float y = gcGraphMin.Y + (gcGraphMax.Y - gcGraphMin.Y) * i / 3f;
            draw.AddLine(new Vector2(gcGraphMin.X, y), new Vector2(gcGraphMax.X, y), grid);
        }

        if (1 < gcSampleCount) {
            Vector2 prev = Vector2.Zero;
            for (int i = 0; i < gcSampleCount; i++) {
                float normalized = Math.Clamp(_gcGraph.Get(i) / maxGcMb, 0f, 1f);
                float x = gcGraphMin.X + (gcGraphMax.X - gcGraphMin.X) * i / (gcSampleCount - 1);
                float y = gcGraphMax.Y - (gcGraphMax.Y - gcGraphMin.Y) * normalized;
                Vector2 current = new Vector2(x, y);
                if (0 < i) draw.AddLine(prev, current, gcColor, 1f);
                prev = current;
            }
        }
        draw.AddText(new Vector2(gcGraphMax.X - 64f, gcGraphMin.Y - 26f), dim, $"{maxGcMb:0.00} MB");

        ImGui.Spacing();
    }

}
