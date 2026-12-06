using System.Diagnostics;
using System.IO;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal sealed class BitmapSessionProbe(MediaCodec expectedCodec)
{
    const int WarmupFrames = 5;
    const int SampleFrames = 60;
    public const int RequiredFrames = WarmupFrames + SampleFrames;
    (int Width, int Height, long Display, int Video)? format;
    PipelineMetrics? metrics;
    int submitted;
    int hardwareDecodeFrames;
    long sampleStart;
    long lastSubmit;

    public void Record(DecodedMedia decoded, string transport, long receivedAt, double submitMilliseconds)
    {
        var frame = decoded.Frame;
        var current = (frame.Width, frame.Height, frame.DisplayGeneration, frame.VideoGeneration);
        format ??= current;
        if (frame.Codec != expectedCodec || transport != "TCP/TLS" || format != current)
        {
            string message = $"Bitmap probe expected {expectedCodec} over TCP/TLS at a fixed size and generation, got {frame.Codec} over {transport} at {frame.Width}x{frame.Height}";
            Console.Error.WriteLine(message);
            throw new IOException(message);
        }

        long now = Stopwatch.GetTimestamp();
        if (++submitted == WarmupFrames)
        {
            sampleStart = now;
            metrics = new();
        }
        if (submitted > WarmupFrames)
        {
            if (decoded.HardwareDecoded) hardwareDecodeFrames++;
            metrics!.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
            metrics.Add("decode", decoded.DecodeMilliseconds);
            metrics.Add("bitmap_submit", submitMilliseconds);
            metrics.Add("decode_to_submit", Stopwatch.GetElapsedTime(decoded.DecodedAt, now).TotalMilliseconds);
            metrics.Add("receive_to_submit", Stopwatch.GetElapsedTime(receivedAt, now).TotalMilliseconds);
            metrics.Add("submit_interval", Stopwatch.GetElapsedTime(lastSubmit, now).TotalMilliseconds);
        }
        lastSubmit = now;
    }

    public bool Report()
    {
        if (submitted != RequiredFrames || metrics is null || format is not { } sample)
        {
            Console.Error.WriteLine($"Bitmap probe collected {submitted} of {RequiredFrames} frames including warmup");
            return false;
        }
        var snapshot = metrics.Snapshot(0, 0);
        double elapsed = Stopwatch.GetElapsedTime(sampleStart, lastSubmit).TotalSeconds;
        Console.WriteLine(FormattableString.Invariant(
            $"bitmap_probe codec={expectedCodec} transport=TCP/TLS size={sample.Width}x{sample.Height} frames={snapshot.Frames} fps={snapshot.Frames / elapsed:F2} hardware_decode_frames={hardwareDecodeFrames} display_generation={sample.Display} video_generation={sample.Video} submitted_application_bytes={snapshot.ApplicationBytes}"));
        foreach (var stage in snapshot.Stages)
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_stage stage={stage.Name} samples={stage.Samples} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
        return true;
    }
}
