using System;
using System.Collections.Generic;
using Silk.NET.OpenGL;

namespace Engine.Graphics;

/// <summary>Optional GPU/CPU stage profiler (GL timer queries). Off unless ENGINE_PROFILE=1.</summary>
public static class FrameProfiler {

    public enum Stage {
        Shadow = 0,
        Sky,
        Opaque,
        AO,
        Transparent,
        Post,
        Present,
        UI,
        Count,
    }

    public readonly struct StageStats {
        public readonly string Name;
        public readonly double GpuMs;
        public readonly double CpuMs;
        public readonly double MaxGpuMs;

        public StageStats (string name, double gpuMs, double cpuMs, double maxGpuMs) {
            Name = name;
            GpuMs = gpuMs;
            CpuMs = cpuMs;
            MaxGpuMs = maxGpuMs;
        }
    }

    public static readonly bool Enabled = Environment.GetEnvironmentVariable("ENGINE_PROFILE") is "1" or "true";

    const int Stages = (int)Stage.Count;
    /// one query per stage per frame; read back once the driver reports the result available
    const int RingSize = 4;

    private static readonly uint[,] _queries = new uint[RingSize, Stages];
    private static readonly bool[,] _inFlight = new bool[RingSize, Stages];
    private static readonly int[,] _stageFrame = new int[RingSize, Stages];

    private static readonly System.Diagnostics.Stopwatch _cpuClock = new();
    private static readonly double[,] _cpuMs = new double[RingSize, Stages];
    private static readonly string[] _names = [
        "Shadow", "Sky", "Opaque", "AO", "Transparent", "Post", "Present", "UI",
    ];

    private static readonly double[] _gpuTotal = new double[Stages];
    private static readonly double[] _gpuMax = new double[Stages];
    private static readonly double[] _cpuTotal = new double[Stages];
    private static long _frames;
    private static int _frame;
    private static int _slot;
    private static bool _ready;

    /// <summary>Begins a stage's timing; returns the CPU timestamp. No-op (returns 0) when disabled.</summary>
    public static long Begin (Stage stage) {
        if (!Enabled) return 0;
        Gfx gl = Renderer.GL;
        int s = (int)stage;
        /// A query may still be in flight from an earlier frame (slow GPU readback); skip that stage's GPU timing.
        if (!_inFlight[_slot, s]) {
            gl.BeginQuery(QueryTarget.TimeElapsed, _queries[_slot, s]);
            _inFlight[_slot, s] = true;
            _stageFrame[_slot, s] = _frame;
        }
        return System.Diagnostics.Stopwatch.GetTimestamp();
    }

    public static void End (Stage stage, long cpuStart) {
        if (!Enabled) return;
        Gfx gl = Renderer.GL;
        int s = (int)stage;
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - cpuStart) * 1000d / System.Diagnostics.Stopwatch.Frequency;
        _cpuMs[_slot, s] = ms;
        if (_inFlight[_slot, s] && _stageFrame[_slot, s] == _frame) {
            gl.EndQuery(QueryTarget.TimeElapsed);
        }
    }

    /// <summary>Call once at frame start: collects finished queries and advances the ring slot.</summary>
    public static void Frame () {
        if (!Enabled) return;
        if (!_ready) Init();

        Gfx gl = Renderer.GL;
        for (int slot = 0; slot < RingSize; slot++) {
            for (int s = 0; s < Stages; s++) {
                if (!_inFlight[slot, s]) continue;
                if (_stageFrame[slot, s] >= _frame - 1) continue; /// still one frame in the pipeline at most
                gl.GetQueryObject(_queries[slot, s], QueryObjectParameterName.QueryResultAvailable, out int available);
                if (available == 0) continue;

                gl.GetQueryObject(_queries[slot, s], QueryObjectParameterName.QueryResult, out long ns);
                double ms = ns / 1_000_000d;
                _gpuTotal[s] += ms;
                if (ms > _gpuMax[s]) _gpuMax[s] = ms;
                _cpuTotal[s] += _cpuMs[slot, s];
                _inFlight[slot, s] = false;
            }
        }

        _frame++;
        _slot = (_slot + 1) % RingSize;
        _frames++;
    }

    public static void Reset () {
        Array.Clear(_gpuTotal);
        Array.Clear(_gpuMax);
        Array.Clear(_cpuTotal);
        _frames = 0;
    }

    public static IEnumerable<StageStats> ReadStats () {
        for (int s = 0; s < Stages; s++) {
            double frames = Math.Max(1, _frames);
            yield return new StageStats(_names[s], _gpuTotal[s] / frames, _cpuTotal[s] / frames, _gpuMax[s]);
        }
    }

    private static void Init () {
        _ready = true;
        Gfx gl = Renderer.GL;
        for (int slot = 0; slot < RingSize; slot++) {
            for (int s = 0; s < Stages; s++) {
                _queries[slot, s] = gl.GenQuery();
                _inFlight[slot, s] = false;
            }
        }
    }

    public static void Dispose () {
        if (!_ready) return;
        _ready = false;
        Gfx gl = Renderer.GL;
        for (int slot = 0; slot < RingSize; slot++)
            for (int s = 0; s < Stages; s++)
                gl.DeleteQuery(_queries[slot, s]);
    }

}
