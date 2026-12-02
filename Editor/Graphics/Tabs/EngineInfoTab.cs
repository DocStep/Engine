using ImGuiNET;
using Engine.Graphics.UI;

namespace Editor.Graphics;


public class EngineInfoTab : IEditorTab {

    public string Name { get; set; } = "Engine Info";
    public bool isActive { get; set; } = true;

    private static readonly string FpsGraphicId = "##FpsGraphic";

    private readonly PerformanceGraphSeries _fpsGraph = new(1000);
    const long GBBytes = 1L << 30;
    const long MBBytes = 1L << 20;
    //const long KBBytes = 1L << 10;

    private readonly PerformanceGraphSeries _gcGraph = new(1000);
    private long _lastFrameTotalBytes = 0;


    public void Draw () {
        ImGui.Begin(Name);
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
        uint gcColor = ImGui.GetColorU32(PerformanceGraphStyle.Gc);

        // Draw background bounding box
        draw.AddRectFilled(origin, containerMax, bg, 4f);


        /// Graph 1: FPS
        Vector2 fpsGraphMin = origin + new Vector2(PerformanceGraphStyle.GraphPadding, PerformanceGraphStyle.GraphTop);
        Vector2 fpsGraphMax = origin + new Vector2(containerSize.X - PerformanceGraphStyle.GraphPadding, 95f);

        draw.AddText(origin + pad, fpsColor, $"{fps:0} FPS");
        draw.AddText(origin + new Vector2(75f, 10f), dim, $"{frameMs:0.0} ms");

        float maxFrameMs = 33.3f;
        int fpsSampleCount = _fpsGraph.Count;
        maxFrameMs = _fpsGraph.Max(maxFrameMs);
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
