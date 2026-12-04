using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Engine;

/// <summary>
/// Unattended benchmark mode for renderer work.
/// Set ENGINE_BENCH=&lt;rendered frames&gt; to run that many frames (after a short warmup),
/// write a frame-time report next to the executable and close the window.
/// Optional: ENGINE_BENCH_WARMUP=&lt;frames&gt;, ENGINE_BENCH_OUT=&lt;path&gt;.
/// </summary>
public static class Bench {

    public static readonly bool Enabled;
    public static readonly int Warmup;
    public static readonly int Frames;
    public static readonly string OutputPath = "";

    private static readonly List<double> _frameMs = new();
    private static readonly List<EngineStats> _stats = new();
    private static int _seen;
    private static bool _finished;

    private static readonly string _shotPath = Environment.GetEnvironmentVariable("ENGINE_SHOT") ?? "";
    private static readonly int _shotFrame = int.TryParse(Environment.GetEnvironmentVariable("ENGINE_SHOT_FRAME"), out int shotFrame) ? shotFrame : 20;
    private static bool _shotTaken;

    static Bench () {
        string? count = Environment.GetEnvironmentVariable("ENGINE_BENCH");
        if (string.IsNullOrWhiteSpace(count) || !int.TryParse(count, out int frames) || frames <= 0) return;

        Enabled = true;
        Frames = frames;
        Warmup = int.TryParse(Environment.GetEnvironmentVariable("ENGINE_BENCH_WARMUP"), out int warmup) ? Math.Max(0, warmup) : 120;
        _frameMs.Capacity = frames + 1;
        OutputPath = Environment.GetEnvironmentVariable("ENGINE_BENCH_OUT") is { Length: > 0 } path
            ? path
            : Path.Combine(AppContext.BaseDirectory, "bench.txt");
    }

    /// <summary>Called once per engine frame with the raw frame delta (seconds).</summary>
    public static void Frame (double deltaSeconds) {
        if (!Enabled || _finished) return;

        _seen++;
        if (_seen <= Warmup) return;

        /// The window has not swapped yet at this point, so the back buffer still holds the
        /// frame that was just rendered.
        if (!_shotTaken && _shotPath.Length > 0 && Warmup + _shotFrame <= _seen) {
            _shotTaken = true;
            Screenshot.Capture(_shotPath);
        }

        double ms = deltaSeconds * 1000d;
        if (double.IsFinite(ms) && ms > 0d) {
            _frameMs.Add(ms);
            _stats.Add(Engine.Instance.Stats);
        }
        if (_frameMs.Count < Frames) return;

        _finished = true;
        WriteReport();
        Windows.Window.Close();
    }

    private static void WriteReport () {
        double[] sorted = _frameMs.ToArray();
        Array.Sort(sorted);

        double sum = 0d;
        foreach (double ms in sorted) sum += ms;
        double avg = sum / sorted.Length;
        double median = Percentile(sorted, 0.50);
        double p95 = Percentile(sorted, 0.95);
        double p99 = Percentile(sorted, 0.99);

        StringBuilder sb = new();
        sb.AppendLine($"bench: frames={sorted.Length} warmup={Warmup}");
        sb.AppendLine($"avg {avg:F3} ms  ({1000d / avg:F0} fps)");
        sb.AppendLine($"p50 {median:F3} ms  ({1000d / median:F0} fps)");
        sb.AppendLine($"p95 {p95:F3} ms  ({1000d / p95:F0} fps)");
        sb.AppendLine($"p99 {p99:F3} ms  ({1000d / p99:F0} fps)");
        sb.AppendLine($"min {sorted[0]:F3} ms  max {sorted[^1]:F3} ms");

        if (_stats.Count > 0) {
            double full = 0d, update = 0d, render = 0d, physics = 0d, components = 0d, fixedUpdate = 0d;
            double input = 0d, f3 = 0d, toRender = 0d, late = 0d, always = 0d;
            foreach (EngineStats stats in _stats) {
                full += stats.LatencyFull;
                update += stats.LatencyUpdate;
                render += stats.LatencyRender;
                input += stats.LatencyInput;
                f3 += stats.LatencyF3;
                toRender += stats.LatencyToRender;
                late += stats.LatencyLate;
                always += stats.LatencyAlways;
                physics += stats.LatencyPhysics;
                components += stats.LatencyComponents;
                fixedUpdate += stats.LatencyFixedUpdate;
            }
            double n = _stats.Count;
            sb.AppendLine($"cpu full {full / n:F3}  update {update / n:F3}  render {render / n:F3}  fixed {fixedUpdate / n:F3}  physics {physics / n:F3}  components {components / n:F3}");
            sb.AppendLine($"cpu checkpoints: input {input / n:F3}  update {update / n:F3}  f3 {f3 / n:F3}  pre-render {toRender / n:F3}  renderer {render / n:F3}  late {late / n:F3}  always {always / n:F3}");
            sb.AppendLine($"cpu outside engine frame (poll/swap): {avg - late / n:F3} ms");
        }

        if (Graphics.FrameProfiler.Enabled) {
            sb.AppendLine("stage            gpu avg   gpu max   cpu avg");
            foreach (Graphics.FrameProfiler.StageStats stats in Graphics.FrameProfiler.ReadStats())
                sb.AppendLine($"{stats.Name,-15} {stats.GpuMs,8:F3} {stats.MaxGpuMs,9:F3} {stats.CpuMs,9:F3}");
        }

        File.WriteAllText(OutputPath, sb.ToString());
        Console.WriteLine(sb.ToString());
    }

    private static double Percentile (double[] sorted, double p) {
        if (sorted.Length == 0) return 0d;
        double position = p * (sorted.Length - 1);
        int lower = (int)Math.Floor(position);
        int upper = Math.Min(sorted.Length - 1, lower + 1);
        double t = position - lower;
        return sorted[lower] * (1d - t) + sorted[upper] * t;
    }

}
