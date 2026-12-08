using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal sealed class BitmapSessionProbe(MediaCodec expectedCodec, ProductionMotionSource? motion = null,
    bool rgbFullFrames = false, bool verifyRgbRefresh = false, bool verifyRemoteMotion = false,
    VideoEncoderPreference? expectedEncoder = null, bool steadyState = false, bool chromaShortGop = false,
    bool verifyChromaRecovery = false)
{
    const int WarmupFrames = 5;
    const int SampleFrames = 60;
    static readonly TimeSpan SteadyWarmup = TimeSpan.FromSeconds(3);
    static readonly TimeSpan SteadySample = TimeSpan.FromSeconds(30);
    public const int RequiredFrames = WarmupFrames + SampleFrames;
    readonly RemoteMotionProbe? remoteMotion = verifyRemoteMotion ? new(allowUnreadablePredictedMarkers: chromaShortGop) : null;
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
    int chromaKeys, chromaPredicted, largestChromaKey;
    double maxKeyInterval, maxAfterKeyInterval;
    bool previousChromaKey;
    readonly object chromaRecoverySync = new();
    int receivedChromaKeys;
    long chromaDropped, chromaDroppedAt, chromaRecoveryIdr, chromaRecovered;
    int chromaDependentAfterDrop;
    double chromaRecoveryMilliseconds;
    double chromaRecoveryIdrMilliseconds, chromaRecoveryDecodeMilliseconds;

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

    public bool SkipChromaReference(MediaFrame frame, long receivedAt)
    {
        if (!verifyChromaRecovery || frame.Codec != MediaCodec.H264444) return false;
        lock (chromaRecoverySync)
        {
            if (frame.KeyFrame) receivedChromaKeys++;
            // Choose the first P frame after the second IDR, with most of the GOP ahead of it.
            if (chromaDropped == 0 && receivedChromaKeys >= (chromaShortGop ? 2 : 15) && frame.KeyFrame != chromaShortGop)
            {
                chromaDropped = frame.Sequence;
                chromaDroppedAt = receivedAt;
                return true;
            }
            if (chromaDropped != 0 && chromaRecoveryIdr == 0 && !frame.KeyFrame) chromaDependentAfterDrop++;
            return false;
        }
    }

    public void RecordChromaDecode(DecodedMedia decoded, long receivedAt)
    {
        var frame = decoded.Frame;
        if (!verifyChromaRecovery || frame.Codec != MediaCodec.H264444) return;
        lock (chromaRecoverySync)
        {
            if (chromaDropped == 0 || chromaRecoveryIdr != 0) return;
            if (!frame.KeyFrame) throw new IOException("Decoded a dependent 4:4:4 frame after losing its reference");
            chromaRecoveryIdr = frame.Sequence;
            chromaRecoveryIdrMilliseconds = Stopwatch.GetElapsedTime(chromaDroppedAt, receivedAt).TotalMilliseconds;
            chromaRecoveryDecodeMilliseconds = decoded.DecodeMilliseconds;
        }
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
        if (verifyChromaRecovery)
        {
            lock (chromaRecoverySync)
            {
                if (chromaDropped != 0 && chromaRecovered == 0 && frame.Sequence > chromaDropped)
                {
                    if (chromaRecoveryIdr <= chromaDropped || frame.Sequence < chromaRecoveryIdr)
                        throw new IOException("Presented a 4:4:4 frame before recovering its reference");
                    chromaRecovered = frame.Sequence;
                    chromaRecoveryMilliseconds = Stopwatch.GetElapsedTime(chromaDroppedAt, now).TotalMilliseconds;
                }
            }
        }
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
            double interval = Stopwatch.GetElapsedTime(lastSubmit, now).TotalMilliseconds;
            metrics.Add("submit_interval", interval);
            if (frame.Codec == MediaCodec.H264444)
            {
                if (frame.KeyFrame)
                {
                    chromaKeys++;
                    largestChromaKey = Math.Max(largestChromaKey, frame.Data.Length);
                    maxKeyInterval = Math.Max(maxKeyInterval, interval);
                    metrics.Add("keyframe_submit_interval", interval);
                }
                else
                {
                    chromaPredicted++;
                    metrics.Add("predicted_submit_interval", interval);
                    if (previousChromaKey)
                    {
                        maxAfterKeyInterval = Math.Max(maxAfterKeyInterval, interval);
                        metrics.Add("after_keyframe_submit_interval", interval);
                    }
                }
            }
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
        previousChromaKey = frame.KeyFrame;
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
        if (expectedCodec == MediaCodec.H264444)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_444_frames keyframes={chromaKeys} predicted={chromaPredicted} largest_keyframe_bytes={largestChromaKey} max_keyframe_interval_ms={maxKeyInterval:F2} max_after_keyframe_ms={maxAfterKeyInterval:F2}"));
            if (chromaKeys == 0 || (chromaPredicted > 0) != chromaShortGop) return false;
        }
        if (verifyChromaRecovery)
        {
            lock (chromaRecoverySync)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"bitmap_probe_444_recovery dropped={chromaDropped} decoded_idr={chromaRecoveryIdr} first_submit={chromaRecovered} dependent_frames={chromaDependentAfterDrop} requests={keyFrameRequests} drop_to_submit_ms={chromaRecoveryMilliseconds:F2} drop_to_idr_receive_ms={chromaRecoveryIdrMilliseconds:F2} idr_decode_ms={chromaRecoveryDecodeMilliseconds:F2}"));
                if (chromaDropped == 0 || chromaRecovered <= chromaDropped || keyFrameRequests != (chromaShortGop ? 1 : 0))
                    return false;
            }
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
        if (steadyState && snapshot.CpuPercent is double cpu && snapshot.WorkingSetBytes is long workingSet)
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_resources viewer_cpu_pct={cpu:F2} viewer_end_working_set_mib={workingSet / 1048576d:F2}"));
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
