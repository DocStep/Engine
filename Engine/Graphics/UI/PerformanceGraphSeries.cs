namespace Engine.Graphics.UI;

/// Shared ring-buffer for the performance graphs shown by the F3 overlay and
/// the Engine Info tab. Rendering is intentionally left to each UI backend.
public sealed class PerformanceGraphSeries {
    public float[] Samples { get; }
    public int NextIndex { get; private set; }
    public int Count { get; private set; }

    public PerformanceGraphSeries (int capacity) {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Samples = new float[capacity];
    }

    public void Add (float value) {
        Samples[NextIndex] = float.IsFinite(value) ? MathF.Max(0f, value) : 0f;
        NextIndex = (NextIndex + 1) % Samples.Length;
        Count = Math.Min(Count + 1, Samples.Length);
    }

    public float Get (int chronologicalIndex) {
        if ((uint)chronologicalIndex >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(chronologicalIndex));
        int index = (NextIndex - Count + chronologicalIndex + Samples.Length) % Samples.Length;
        return Samples[index];
    }

    public float Max (float baseline) {
        float result = baseline;
        for (int i = 0; i < Count; i++) result = MathF.Max(result, Get(i));
        return MathF.Max(result, 0.01f);
    }
}
