using System.Diagnostics;

namespace RelaxDesk.Core.Media;

public enum LatencyStage { Rtt, Video, Audio, Skew, Capture, Encode, Transit, Render, AudioQueue }

public readonly record struct LatencyReading(double? Current, double? Mean, double? P95)
{
    public static string Ms(double? value, bool estimate = false) =>
        value.HasValue ? $"{(estimate ? "≈" : "")}{value:F0} ms" : "—";
}

// Host QPC and local Stopwatch run in different epochs. Only matched control
// probes may establish the offset. Keep raw deltas until a clock sample exists.
public sealed class MediaLatency(TimeProvider? provider = null)
{
    public const string Capability = "media-clock-v1";
    private readonly TimeProvider time = provider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Queue<(double At, double Rtt, double Offset)> probes = new();
    private readonly Queue<(double At, double Value)>[] samples =
        Enum.GetValues<LatencyStage>().Select(_ => new Queue<(double, double)>()).ToArray();
    private readonly (long Sequence, long At)[] received = new (long, long)[128];
    private readonly (double At, double Value)[] last = new (double, double)[Enum.GetValues<LatencyStage>().Length];
    private double Now => time.GetTimestamp() * (1000d / time.TimestampFrequency);

    public void Pong(double rtt, long? host100Ns)
    {
        if (!double.IsFinite(rtt) || rtt is < 0 or > 60000) return;
        lock (gate)
        {
            double now = Now;
            Add(LatencyStage.Rtt, now, rtt);
            if (host100Ns is not > 0 || rtt > 2000) return;
            while (probes.Count >= 64) probes.Dequeue();
            probes.Enqueue((now, rtt, now - rtt / 2 - host100Ns.Value / 10000d));
        }
    }

    private void Add(LatencyStage stage, double now, double value)
    {
        var q = samples[(int)stage];
        while (q.Count >= 2400 || q.TryPeek(out var first) && now - first.At > 10000) q.Dequeue();
        last[(int)stage] = (now, value);
        q.Enqueue((now, value));
    }

    public void Received(long sequence)
    {
        lock (gate) received[(int)(sequence & 127)] = (sequence, Stopwatch.GetTimestamp());
    }

    public void Presented(MediaFrame frame, long receivedAt = 0)
    {
        lock (gate)
        {
            double now = Now;
            var slot = received[(int)(frame.Sequence & 127)];
            if (receivedAt == 0 && slot.Sequence == frame.Sequence) receivedAt = slot.At;
            double capture = frame.CaptureMicroseconds / 1000d, encode = frame.EncodeMicroseconds / 1000d;
            if (capture is < 0 or > 60000 || encode is < 0 or > 60000) return;
            Add(LatencyStage.Capture, now, capture);
            Add(LatencyStage.Encode, now, encode);
            double delta = now - frame.Timestamp100Ns / 10000d;
            if (receivedAt > 0)
            {
                double render = Stopwatch.GetElapsedTime(receivedAt).TotalMilliseconds;
                if (render is >= 0 and <= 60000)
                {
                    Add(LatencyStage.Render, now, render);
                    Add(LatencyStage.Transit, now, delta - encode - render);
                }
            }
            Add(LatencyStage.Video, now, delta + capture);
        }
    }

    public void Audio(long host100Ns, double queueMs)
    {
        if (host100Ns <= 0 || !double.IsFinite(queueMs) || queueMs is < 0 or > 5000) return;
        lock (gate)
        {
            double now = Now;
            Add(LatencyStage.AudioQueue, now, queueMs);
            double audio = now - host100Ns / 10000d + queueMs;
            Add(LatencyStage.Audio, now, audio);
            var video = last[(int)LatencyStage.Video];
            if (samples[(int)LatencyStage.Video].Count > 0 && now - video.At <= 250)
                Add(LatencyStage.Skew, now, Math.Abs(audio - video.Value));
        }
    }

    public string Hud(Func<string, string> get) =>
        $"{get("Latency.Video")} {LatencyReading.Ms(Read(LatencyStage.Video, true).Current, true)}   ·   " +
        $"{get("Latency.Audio")} {LatencyReading.Ms(Read(LatencyStage.Audio, true).Current, true)}";

    public string[] Row(LatencyStage stage, Func<string, string> get)
    {
        var r = Read(stage);
        bool estimate = stage is LatencyStage.Video or LatencyStage.Audio or LatencyStage.Skew or LatencyStage.Transit;
        return [get("Latency." + stage), LatencyReading.Ms(r.Current, estimate),
            LatencyReading.Ms(r.Mean, estimate), LatencyReading.Ms(r.P95, estimate)];
    }

    public LatencyReading Read(LatencyStage stage, bool currentOnly = false)
    {
        double? current;
        double[] values;
        int count = 0;
        lock (gate)
        {
            double now = Now;
            while (probes.TryPeek(out var probe) && now - probe.At > 30000) probes.Dequeue();
            double offset = 0;
            if (stage is LatencyStage.Video or LatencyStage.Audio or LatencyStage.Transit or LatencyStage.Skew)
            {
                if (probes.Count == 0) return default;
                if (stage != LatencyStage.Skew) offset = probes.MinBy(x => x.Rtt).Offset;
            }
            var q = samples[(int)stage];
            while (q.TryPeek(out var first) && now - first.At > 10000) q.Dequeue();
            if (q.Count == 0) return default;
            var latest = last[(int)stage];
            double value = latest.Value - offset;
            current = now - latest.At <= (stage == LatencyStage.Rtt ? 10000 : 2000)
                && value is >= 0 and <= 60000 ? value : null;
            if (currentOnly) return new(current, null, null);
            values = new double[q.Count];
            foreach (var sample in q)
            {
                double adjusted = sample.Value - offset;
                if (adjusted is >= 0 and <= 60000) values[count++] = adjusted;
            }
        }
        // Keep percentile sorting off the media callbacks' critical section.
        if (count == 0) return default;
        Array.Sort(values, 0, count);
        return new(current, values.Sum() / count, values[(int)Math.Ceiling(count * .95) - 1]);
    }
}
