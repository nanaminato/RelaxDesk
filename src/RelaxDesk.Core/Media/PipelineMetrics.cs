using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RelaxDesk.Core.Media;

public sealed record StageTiming(string Name, int Samples, double P50Milliseconds, double P95Milliseconds)
{
    public double? RecentMeanMilliseconds { get; init; }
    public double P99Milliseconds { get; init; }
}

public sealed record PipelineSnapshot(long Frames, long ApplicationBytes, double ElapsedSeconds, long Dropped, int QueueDepth, double? CpuPercent, long? WorkingSetBytes, long InvalidSamples, StageTiming[] Stages);

public readonly record struct PipelineCounters(long Frames, long ApplicationBytes, double ElapsedSeconds);

public sealed record PipelineRate(double FramesPerSecond, double ApplicationMegabitsPerSecond)
{
    public static PipelineRate Between(PipelineSnapshot? previous, PipelineSnapshot current)
        => BetweenCounters(new(previous?.Frames ?? 0, previous?.ApplicationBytes ?? 0, previous?.ElapsedSeconds ?? 0),
            new(current.Frames, current.ApplicationBytes, current.ElapsedSeconds));

    public static PipelineRate BetweenCounters(PipelineCounters previous, PipelineCounters current)
    {
        double seconds = current.ElapsedSeconds - previous.ElapsedSeconds;
        long frames = current.Frames - previous.Frames, bytes = current.ApplicationBytes - previous.ApplicationBytes;
        return seconds <= 0 || frames < 0 || bytes < 0 ? new(0, 0) : new(frames / seconds, bytes * 8d / seconds / 1_000_000);
    }
}

public sealed class PipelineMetrics
{
    public const int StageLimit = 32, SampleLimit = 4096;

    private sealed class StageBucket
    {
        private (long At, double Milliseconds)[] _ring = new (long, double)[64];
        private int _count;
        private int _next;

        public void Add(long at, double milliseconds)
        {
            if (_count < _ring.Length)
            {
                _ring[_count++] = (at, milliseconds);
                return;
            }
            if (_ring.Length < SampleLimit)
            {
                int nextSize = Math.Min(_ring.Length * 2, SampleLimit);
                Array.Resize(ref _ring, nextSize);
                _ring[_count++] = (at, milliseconds);
                return;
            }
            _ring[_next] = (at, milliseconds);
            _next = (_next + 1) & (SampleLimit - 1);
        }

        public (long At, double Milliseconds)[] Copy() => _ring.AsSpan(0, _count).ToArray();
    }

    private readonly Dictionary<string, StageBucket> _stages = new(StageLimit, StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly TimeSpan? _cpuStart;
    private long _bytes, _frames, _invalid;
    private readonly Lock _sync = new();

    public PipelineMetrics(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        try { using var process = Process.GetCurrentProcess(); _cpuStart = process.TotalProcessorTime; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { }
    }

    private static bool IsValidStageName(string stage)
    {
        if (stage.Length is < 1 or > 64) return false;
        for (int i = 0; i < stage.Length; i++)
        {
            char c = stage[i];
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')) return false;
        }
        return true;
    }

    public void Add(string stage, double milliseconds)
    {
        if (stage is null || !double.IsFinite(milliseconds) || milliseconds < 0)
        {
            Interlocked.Increment(ref _invalid);
            return;
        }
        long now = _clock.GetTimestamp();
        lock (_sync)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_stages, stage);
            StageBucket bucket;
            if (Unsafe.IsNullRef(ref slot))
            {
                if (!IsValidStageName(stage) || _stages.Count == StageLimit)
                {
                    Interlocked.Increment(ref _invalid);
                    return;
                }
                bucket = new StageBucket();
                _stages.Add(stage, bucket);
            }
            else
            {
                bucket = slot;
            }
            // Bounded diagnostics; report whole-session totals plus at most the latest 4096 timings.
            bucket.Add(now, milliseconds);
        }
    }

    public void Traffic(long length)
    {
        if (length < 0) { Interlocked.Increment(ref _invalid); return; }
        Interlocked.Add(ref _bytes, length);
    }

    public void Frame(int length)
    {
        if (length < 0) { Interlocked.Increment(ref _invalid); return; }
        Interlocked.Increment(ref _frames);
        Traffic(length);
    }

    public PipelineCounters ReadCounters() => new(Interlocked.Read(ref _frames), Interlocked.Read(ref _bytes),
        Math.Max(_clock.GetElapsedTime(_started).TotalSeconds, .001));

    public PipelineSnapshot Snapshot(long dropped, int depth)
    {
        double elapsed = Math.Max(_clock.GetElapsedTime(_started).TotalSeconds, .001);
        KeyValuePair<string, (long At, double Milliseconds)[]>[] samples;
        lock (_sync) samples = _stages.Select(pair => new KeyValuePair<string, (long At, double Milliseconds)[]>(pair.Key, pair.Value.Copy())).ToArray();
        long now = _clock.GetTimestamp();
        var timings = samples.Select(pair =>
        {
            double[] sorted = pair.Value.Select(sample => sample.Milliseconds).Order().ToArray();
            double P(double q) => sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * q) - 1, 0, sorted.Length - 1)];
            return new StageTiming(pair.Key, sorted.Length, P(.5), P(.95))
            {
                P99Milliseconds = P(.99),
                RecentMeanMilliseconds = pair.Value.Where(sample => _clock.GetElapsedTime(sample.At, now).TotalSeconds <= 10)
                    .Average(sample => (double?)sample.Milliseconds)
            };
        }).ToArray();
        double? cpu = null;
        long? memory = null;
        try
        {
            using var process = Process.GetCurrentProcess();
            if (_cpuStart is { } start) cpu = (process.TotalProcessorTime - start).TotalSeconds / elapsed / Environment.ProcessorCount * 100;
            memory = process.WorkingSet64;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { }
        return new(Interlocked.Read(ref _frames), Interlocked.Read(ref _bytes), elapsed, Math.Max(0, dropped), Math.Max(0, depth), cpu, memory, Interlocked.Read(ref _invalid), timings);
    }

    public string Report(long dropped, int depth)
    {
        var snapshot = Snapshot(dropped, depth);
        var rate = PipelineRate.Between(null, snapshot);
        return $"frames={snapshot.Frames} elapsed_s={snapshot.ElapsedSeconds:F2} fps={rate.FramesPerSecond:F2} wire_mbps={rate.ApplicationMegabitsPerSecond:F3} process_cpu_pct={snapshot.CpuPercent?.ToString("F2") ?? "unavailable"} gpu_pct=unavailable dropped={snapshot.Dropped} queue_depth={snapshot.QueueDepth} working_set_mib={(snapshot.WorkingSetBytes / 1048576d)?.ToString("F2") ?? "unavailable"} invalid_samples={snapshot.InvalidSamples} " +
            string.Join(' ', snapshot.Stages.Select(stage => $"{stage.Name}_p50_ms={stage.P50Milliseconds:F2} {stage.Name}_p95_ms={stage.P95Milliseconds:F2}"));
    }
}
