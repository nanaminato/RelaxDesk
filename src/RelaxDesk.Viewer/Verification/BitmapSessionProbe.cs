using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal sealed class BitmapSessionProbe(MediaCodec expectedCodec, ProductionMotionSource? motion = null,
    bool rgbFullFrames = false, bool verifyRgbRefresh = false, bool verifyRemoteMotion = false,
    VideoEncoderPreference? expectedEncoder = null, bool steadyState = false)
{
    const int WarmupFrames = 5;
    const int SampleFrames = 60;
    static readonly TimeSpan SteadyWarmup = TimeSpan.FromSeconds(3);
    static readonly TimeSpan SteadySample = TimeSpan.FromSeconds(30);
    public const int RequiredFrames = WarmupFrames + SampleFrames;
    readonly RemoteMotionProbe? remoteMotion = verifyRemoteMotion ? new() : null;
    (int Width, int Height, long Display, int Video)? format;
    PipelineMetrics? metrics;
    int submitted;
    int hardwareEncodeFrames;
    int hardwareDecodeFrames;
    int excludedSourceTimestamps;
    int rgbTiles, rgbDeltas;
    int receivedDeltas, framesUntilRefresh;
    long skippedReference, refreshSequence;
    long firstSubmit;
    long sampleStart;
    DateTimeOffset sampleStartUtc;
    int measuredWarmupFrames;
    long lastSubmit;

    public bool Complete { get; private set; }
    public bool ExpectsRgbDelta => expectedCodec == MediaCodec.DeflateBgra && !rgbFullFrames;

    public static VideoEncoderPreference? EncoderPreference(string mode) => mode switch
    {
        "h264-hardware" or "h264-hardware-policy" => VideoEncoderPreference.HardwarePreferred,
        "h264-software" => VideoEncoderPreference.SoftwareOnly,
        _ => null
    };

    public bool SkipRgbReference(MediaFrame frame)
    {
        if (!verifyRgbRefresh) return false;
        if (skippedReference == 0)
        {
            if (frame.Codec != MediaCodec.DeflateBgraDelta || ++receivedDeltas != 10) return false;
            skippedReference = frame.Sequence;
            return true;
        }
        if (refreshSequence == 0)
        {
            framesUntilRefresh++;
            if (frame.KeyFrame) refreshSequence = frame.Sequence;
        }
        return false;
    }

    public void Record(DecodedMedia decoded, string transport, long receivedAt, double submitMilliseconds, BitmapSource? bitmap)
    {
        if (Complete) return;

        var frame = decoded.Frame;
        var current = (frame.Width, frame.Height, frame.DisplayGeneration, frame.VideoGeneration);
        format ??= current;
        if (VideoEncoderStatusProtocol.BaseCodec(frame.Codec) != expectedCodec || (rgbFullFrames && frame.Codec != expectedCodec) ||
            transport != "TCP/TLS" || format != current)
        {
            string message = $"Bitmap probe expected {expectedCodec} over TCP/TLS at a fixed size and generation, got {frame.Codec} over {transport} at {frame.Width}x{frame.Height}";
            Console.Error.WriteLine(message);
            throw new IOException(message);
        }
        if (expectedEncoder is { } encoder && frame.HardwareEncoded != (encoder == VideoEncoderPreference.HardwarePreferred))
        {
            string message = $"Bitmap probe requested {encoder}, received {(frame.HardwareEncoded ? "hardware" : "software")} encoded H.264 at frame {frame.Sequence}";
            Console.Error.WriteLine(message);
            throw new IOException(message);
        }

        long now = Stopwatch.GetTimestamp();
        long? paintRequested = motion?.Observe(decoded, bitmap);
        if (motion is not null && paintRequested is null) return;
        if (remoteMotion?.Observe(decoded, bitmap) == false) return;
        if (++submitted == 1) firstSubmit = now;
        if (metrics is null)
        {
            if (submitted < WarmupFrames || (steadyState && Stopwatch.GetElapsedTime(firstSubmit, now) < SteadyWarmup)) return;
            measuredWarmupFrames = submitted;
            sampleStart = now;
            if (steadyState) sampleStartUtc = DateTimeOffset.UtcNow;
            metrics = new();
        }
        else
        {
            if (frame.HardwareEncoded) hardwareEncodeFrames++;
            if (decoded.HardwareDecoded) hardwareDecodeFrames++;
            if (frame.Codec == MediaCodec.DeflateBgraTiles) rgbTiles++;
            if (frame.Codec == MediaCodec.DeflateBgraDelta) rgbDeltas++;
            metrics.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
            metrics.Add("decode", decoded.DecodeMilliseconds);
            metrics.Add("bitmap_submit", submitMilliseconds);
            metrics.Add("decode_to_submit", Stopwatch.GetElapsedTime(decoded.DecodedAt, now).TotalMilliseconds);
            metrics.Add("receive_to_submit", Stopwatch.GetElapsedTime(receivedAt, now).TotalMilliseconds);
            metrics.Add("submit_interval", Stopwatch.GetElapsedTime(lastSubmit, now).TotalMilliseconds);
            metrics.Add("host_capture", frame.CaptureMicroseconds / 1000d);
            metrics.Add("host_encode", frame.EncodeMicroseconds / 1000d);
            if (paintRequested is { } started)
            {
                metrics.Add("paint_request_to_submit", Stopwatch.GetElapsedTime(started, now).TotalMilliseconds);
                // Capture metadata uses the local Windows QPC clock. Media timestamps are stream-relative.
                long sourceTime = decoded.Metadata.Timestamp;
                TimeSpan? sourceToReceive = started <= sourceTime && sourceTime <= receivedAt
                    ? Stopwatch.GetElapsedTime(sourceTime, receivedAt) : null;
                // The interval must contain the reported Host encode work to support this split.
                if (sourceToReceive is { } receiveDelay && receiveDelay.TotalMicroseconds >= frame.EncodeMicroseconds)
                {
                    metrics.Add("paint_request_to_source", Stopwatch.GetElapsedTime(started, sourceTime).TotalMilliseconds);
                    metrics.Add("source_to_receive", receiveDelay.TotalMilliseconds);
                }
                else excludedSourceTimestamps++;
            }
            Complete = steadyState ? Stopwatch.GetElapsedTime(sampleStart, now) >= SteadySample : submitted == RequiredFrames;
        }
        lastSubmit = now;
    }

    public bool Report(int keyFrameRequests)
    {
        motion?.Report();
        remoteMotion?.Report();
        if (!Complete || metrics is null || format is not { } sample)
        {
            Console.Error.WriteLine(steadyState
                ? $"Bitmap probe did not complete the 30-second sample ({submitted} frames including warmup)"
                : $"Bitmap probe collected {submitted} of {RequiredFrames} frames including warmup");
            return false;
        }
        if (ExpectsRgbDelta && motion is not null && rgbDeltas == 0)
        {
            Console.Error.WriteLine("RGB bitmap probe did not present a negotiated delta frame");
            return false;
        }
        if (verifyRgbRefresh)
        {
            Console.WriteLine($"bitmap_probe_rgb_refresh dropped={skippedReference} independent={refreshSequence} frames_after_drop={framesUntilRefresh} requests={keyFrameRequests}");
            if (skippedReference == 0 || refreshSequence <= skippedReference || framesUntilRefresh is < 2 or > 5 || keyFrameRequests != 1)
                return false;
        }
        var snapshot = metrics.Snapshot(0, 0);
        TimeSpan measurement = Stopwatch.GetElapsedTime(sampleStart, lastSubmit);
        double elapsed = measurement.TotalSeconds;
        if (steadyState)
        {
            if (snapshot.Frames < SampleFrames)
            {
                Console.Error.WriteLine($"Bitmap probe collected {snapshot.Frames} frames in the steady-state window, expected at least {SampleFrames}");
                return false;
            }
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_window warmup_frames={measuredWarmupFrames} warmup_s={Stopwatch.GetElapsedTime(firstSubmit, sampleStart).TotalSeconds:F3} sample_s={elapsed:F3} sample_start_utc={sampleStartUtc:O} sample_end_utc={sampleStartUtc + measurement:O}"));
        }
        Console.WriteLine(FormattableString.Invariant(
            $"bitmap_probe codec={expectedCodec} transport=TCP/TLS size={sample.Width}x{sample.Height} frames={snapshot.Frames} fps={snapshot.Frames / elapsed:F2} hardware_encode_frames={hardwareEncodeFrames} hardware_decode_frames={hardwareDecodeFrames} display_generation={sample.Display} video_generation={sample.Video} submitted_application_bytes={snapshot.ApplicationBytes}"));
        if (motion is not null)
            Console.WriteLine($"bitmap_probe_source_timing included={snapshot.Frames - excludedSourceTimestamps} excluded={excludedSourceTimestamps}");
        if (expectedCodec == MediaCodec.DeflateBgra)
            Console.WriteLine($"bitmap_probe_rgb full={snapshot.Frames - rgbTiles - rgbDeltas} tiles={rgbTiles} delta={rgbDeltas}");
        foreach (var stage in snapshot.Stages)
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_stage stage={stage.Name} samples={stage.Samples} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
        return true;
    }
}
