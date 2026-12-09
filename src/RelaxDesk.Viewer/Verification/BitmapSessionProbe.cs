using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Verification;

internal sealed class BitmapSessionProbe(MediaCodec expectedCodec, ProductionMotionSource? motion = null,
    bool rgbFullFrames = false, bool verifyRgbRefresh = false, bool verifyRemoteMotion = false,
    VideoEncoderPreference? expectedEncoder = null, bool steadyState = false, bool chromaShortGop = false,
    bool verifyChromaRecovery = false)
{
    private const int WarmupFrames = 5;
    private const int SampleFrames = 60;
    private static readonly TimeSpan SteadyWarmup = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SteadySample = TimeSpan.FromSeconds(30);
    public const int RequiredFrames = WarmupFrames + SampleFrames;
    private readonly RemoteMotionProbe? _remoteMotion = verifyRemoteMotion ? new(allowUnreadablePredictedMarkers: chromaShortGop) : null;
    private (int Width, int Height, long Display, int Video)? _format;
    private PipelineMetrics? _metrics;
    private int _submitted;
    private int _hardwareEncodeFrames;
    private int _hardwareDecodeFrames;
    private int _excludedSourceTimestamps;
    private int _rgbTiles, _rgbDeltas;
    private int _receivedDeltas, _framesUntilRefresh;
    private long _skippedReference, _refreshSequence;
    private long _firstSubmit;
    private long _sampleStart;
    private DateTimeOffset _sampleStartUtc;
    private int _measuredWarmupFrames;
    private long _lastSubmit;
    private int _chromaKeys, _chromaPredicted, _largestChromaKey;
    private double _maxKeyInterval, _maxAfterKeyInterval;
    private bool _previousChromaKey;
    private readonly object _chromaRecoverySync = new();
    private int _receivedChromaKeys;
    private long _chromaDropped, _chromaDroppedAt, _chromaRecoveryIdr, _chromaRecovered;
    private int _chromaDependentAfterDrop;
    private double _chromaRecoveryMilliseconds;
    private double _chromaRecoveryIdrMilliseconds, _chromaRecoveryDecodeMilliseconds;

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
        if (_skippedReference == 0)
        {
            if (frame.Codec != MediaCodec.DeflateBgraDelta || ++_receivedDeltas != 10) return false;
            _skippedReference = frame.Sequence;
            return true;
        }
        if (_refreshSequence == 0)
        {
            _framesUntilRefresh++;
            if (frame.KeyFrame) _refreshSequence = frame.Sequence;
        }
        return false;
    }

    public bool SkipChromaReference(MediaFrame frame, long receivedAt)
    {
        if (!verifyChromaRecovery || frame.Codec != MediaCodec.H264444) return false;
        lock (_chromaRecoverySync)
        {
            if (frame.KeyFrame) _receivedChromaKeys++;
            // Choose the first P frame after the second IDR, with most of the GOP ahead of it.
            if (_chromaDropped == 0 && _receivedChromaKeys >= (chromaShortGop ? 2 : 15) && frame.KeyFrame != chromaShortGop)
            {
                _chromaDropped = frame.Sequence;
                _chromaDroppedAt = receivedAt;
                return true;
            }
            if (_chromaDropped != 0 && _chromaRecoveryIdr == 0 && !frame.KeyFrame) _chromaDependentAfterDrop++;
            return false;
        }
    }

    public void RecordChromaDecode(DecodedMedia decoded, long receivedAt)
    {
        var frame = decoded.Frame;
        if (!verifyChromaRecovery || frame.Codec != MediaCodec.H264444) return;
        lock (_chromaRecoverySync)
        {
            if (_chromaDropped == 0 || _chromaRecoveryIdr != 0) return;
            if (!frame.KeyFrame) throw new IOException("Decoded a dependent 4:4:4 frame after losing its reference");
            _chromaRecoveryIdr = frame.Sequence;
            _chromaRecoveryIdrMilliseconds = Stopwatch.GetElapsedTime(_chromaDroppedAt, receivedAt).TotalMilliseconds;
            _chromaRecoveryDecodeMilliseconds = decoded.DecodeMilliseconds;
        }
    }

    public void Record(DecodedMedia decoded, string transport, long receivedAt, double submitMilliseconds, BitmapSource? bitmap)
    {
        if (Complete) return;

        var frame = decoded.Frame;
        var current = (frame.Width, frame.Height, frame.DisplayGeneration, frame.VideoGeneration);
        _format ??= current;
        if (VideoEncoderStatusProtocol.BaseCodec(frame.Codec) != expectedCodec || (rgbFullFrames && frame.Codec != expectedCodec) ||
            transport != "TCP/TLS" || _format != current)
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
            lock (_chromaRecoverySync)
            {
                if (_chromaDropped != 0 && _chromaRecovered == 0 && frame.Sequence > _chromaDropped)
                {
                    if (_chromaRecoveryIdr <= _chromaDropped || frame.Sequence < _chromaRecoveryIdr)
                        throw new IOException("Presented a 4:4:4 frame before recovering its reference");
                    _chromaRecovered = frame.Sequence;
                    _chromaRecoveryMilliseconds = Stopwatch.GetElapsedTime(_chromaDroppedAt, now).TotalMilliseconds;
                }
            }
        }
        long? paintRequested = motion?.Observe(decoded, bitmap);
        if (motion is not null && paintRequested is null) return;
        if (_remoteMotion?.Observe(decoded, bitmap) == false) return;
        if (++_submitted == 1) _firstSubmit = now;
        if (_metrics is null)
        {
            if (_submitted < WarmupFrames || (steadyState && Stopwatch.GetElapsedTime(_firstSubmit, now) < SteadyWarmup)) return;
            _measuredWarmupFrames = _submitted;
            _sampleStart = now;
            if (steadyState) _sampleStartUtc = DateTimeOffset.UtcNow;
            _metrics = new();
        }
        else
        {
            if (frame.HardwareEncoded) _hardwareEncodeFrames++;
            if (decoded.HardwareDecoded) _hardwareDecodeFrames++;
            switch (frame.Codec)
            {
                case MediaCodec.DeflateBgraTiles:
                    _rgbTiles++;
                    break;
                case MediaCodec.DeflateBgraDelta:
                    _rgbDeltas++;
                    break;
            }

            _metrics.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
            _metrics.Add("decode", decoded.DecodeMilliseconds);
            _metrics.Add("bitmap_submit", submitMilliseconds);
            _metrics.Add("decode_to_submit", Stopwatch.GetElapsedTime(decoded.DecodedAt, now).TotalMilliseconds);
            _metrics.Add("receive_to_submit", Stopwatch.GetElapsedTime(receivedAt, now).TotalMilliseconds);
            double interval = Stopwatch.GetElapsedTime(_lastSubmit, now).TotalMilliseconds;
            _metrics.Add("submit_interval", interval);
            if (frame.Codec == MediaCodec.H264444)
            {
                if (frame.KeyFrame)
                {
                    _chromaKeys++;
                    _largestChromaKey = Math.Max(_largestChromaKey, frame.Data.Length);
                    _maxKeyInterval = Math.Max(_maxKeyInterval, interval);
                    _metrics.Add("keyframe_submit_interval", interval);
                }
                else
                {
                    _chromaPredicted++;
                    _metrics.Add("predicted_submit_interval", interval);
                    if (_previousChromaKey)
                    {
                        _maxAfterKeyInterval = Math.Max(_maxAfterKeyInterval, interval);
                        _metrics.Add("after_keyframe_submit_interval", interval);
                    }
                }
            }
            _metrics.Add("host_capture", frame.CaptureMicroseconds / 1000d);
            _metrics.Add("host_encode", frame.EncodeMicroseconds / 1000d);
            if (paintRequested is { } started)
            {
                _metrics.Add("paint_request_to_submit", Stopwatch.GetElapsedTime(started, now).TotalMilliseconds);
                // Capture metadata uses the local Windows QPC clock. Media timestamps are stream-relative.
                long sourceTime = decoded.Metadata.Timestamp;
                TimeSpan? sourceToReceive = started <= sourceTime && sourceTime <= receivedAt
                    ? Stopwatch.GetElapsedTime(sourceTime, receivedAt) : null;
                // The interval must contain the reported Host encode work to support this split.
                if (sourceToReceive is { } receiveDelay && receiveDelay.TotalMicroseconds >= frame.EncodeMicroseconds)
                {
                    _metrics.Add("paint_request_to_source", Stopwatch.GetElapsedTime(started, sourceTime).TotalMilliseconds);
                    _metrics.Add("source_to_receive", receiveDelay.TotalMilliseconds);
                }
                else _excludedSourceTimestamps++;
            }
            Complete = steadyState ? Stopwatch.GetElapsedTime(_sampleStart, now) >= SteadySample : _submitted == RequiredFrames;
        }
        _lastSubmit = now;
        _previousChromaKey = frame.KeyFrame;
    }

    public bool Report(int keyFrameRequests)
    {
        motion?.Report();
        _remoteMotion?.Report();
        if (!Complete || _metrics is null || _format is not { } sample)
        {
            Console.Error.WriteLine(steadyState
                ? $"Bitmap probe did not complete the 30-second sample ({_submitted} frames including warmup)"
                : $"Bitmap probe collected {_submitted} of {RequiredFrames} frames including warmup");
            return false;
        }
        if (ExpectsRgbDelta && motion is not null && _rgbDeltas == 0)
        {
            Console.Error.WriteLine("RGB bitmap probe did not present a negotiated delta frame");
            return false;
        }
        if (verifyRgbRefresh)
        {
            Console.WriteLine($"bitmap_probe_rgb_refresh dropped={_skippedReference} independent={_refreshSequence} frames_after_drop={_framesUntilRefresh} requests={keyFrameRequests}");
            if (_skippedReference == 0 || _refreshSequence <= _skippedReference || _framesUntilRefresh is < 2 or > 5 || keyFrameRequests != 1)
                return false;
        }
        if (expectedCodec == MediaCodec.H264444)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_444_frames keyframes={_chromaKeys} predicted={_chromaPredicted} largest_keyframe_bytes={_largestChromaKey} max_keyframe_interval_ms={_maxKeyInterval:F2} max_after_keyframe_ms={_maxAfterKeyInterval:F2}"));
            if (_chromaKeys == 0 || (_chromaPredicted > 0) != chromaShortGop) return false;
        }
        if (verifyChromaRecovery)
        {
            lock (_chromaRecoverySync)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"bitmap_probe_444_recovery dropped={_chromaDropped} decoded_idr={_chromaRecoveryIdr} first_submit={_chromaRecovered} dependent_frames={_chromaDependentAfterDrop} requests={keyFrameRequests} drop_to_submit_ms={_chromaRecoveryMilliseconds:F2} drop_to_idr_receive_ms={_chromaRecoveryIdrMilliseconds:F2} idr_decode_ms={_chromaRecoveryDecodeMilliseconds:F2}"));
                if (_chromaDropped == 0 || _chromaRecovered <= _chromaDropped || keyFrameRequests != (chromaShortGop ? 1 : 0))
                    return false;
            }
        }
        var snapshot = _metrics.Snapshot(0, 0);
        TimeSpan measurement = Stopwatch.GetElapsedTime(_sampleStart, _lastSubmit);
        double elapsed = measurement.TotalSeconds;
        if (steadyState)
        {
            if (snapshot.Frames < SampleFrames)
            {
                Console.Error.WriteLine($"Bitmap probe collected {snapshot.Frames} frames in the steady-state window, expected at least {SampleFrames}");
                return false;
            }
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_window warmup_frames={_measuredWarmupFrames} warmup_s={Stopwatch.GetElapsedTime(_firstSubmit, _sampleStart).TotalSeconds:F3} sample_s={elapsed:F3} sample_start_utc={_sampleStartUtc:O} sample_end_utc={_sampleStartUtc + measurement:O}"));
        }
        if (steadyState && snapshot.CpuPercent is double cpu && snapshot.WorkingSetBytes is long workingSet)
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_resources viewer_cpu_pct={cpu:F2} viewer_end_working_set_mib={workingSet / 1048576d:F2}"));
        Console.WriteLine(FormattableString.Invariant(
            $"bitmap_probe codec={expectedCodec} transport=TCP/TLS size={sample.Width}x{sample.Height} frames={snapshot.Frames} fps={snapshot.Frames / elapsed:F2} hardware_encode_frames={_hardwareEncodeFrames} hardware_decode_frames={_hardwareDecodeFrames} display_generation={sample.Display} video_generation={sample.Video} submitted_application_bytes={snapshot.ApplicationBytes}"));
        if (motion is not null)
            Console.WriteLine($"bitmap_probe_source_timing included={snapshot.Frames - _excludedSourceTimestamps} excluded={_excludedSourceTimestamps}");
        if (expectedCodec == MediaCodec.DeflateBgra)
            Console.WriteLine($"bitmap_probe_rgb full={snapshot.Frames - _rgbTiles - _rgbDeltas} tiles={_rgbTiles} delta={_rgbDeltas}");
        foreach (var stage in snapshot.Stages)
            Console.WriteLine(FormattableString.Invariant(
                $"bitmap_probe_stage stage={stage.Name} samples={stage.Samples} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
        return true;
    }
}
