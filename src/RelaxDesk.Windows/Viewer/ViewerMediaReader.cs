using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Viewer;

// One pending read per session. Redraws must never start a second read.
// The caller closes video before disposing this worker to unblock the last read.
internal sealed class ViewerMediaReader(SessionClient connection, WaitHandle repaint, CancellationToken cancellation)
    : IDisposable
{
    private readonly AutoResetEvent _ready = new(false);
    private WaitHandle[]? _wake;
    private Task<MediaFrame>? _pending;
    private Task? _notification;
    private readonly bool _capH264 = connection.Capabilities.Contains("h264");
    private readonly bool _capHevc = connection.Capabilities.Contains(MediaProtocol.Hevc);
    private readonly bool _capAv1 = connection.Capabilities.Contains(MediaProtocol.Av1);
    private readonly bool _capH264444 = connection.Capabilities.Contains("h264-444");
    private readonly bool _capHevc444 = connection.Capabilities.Contains(MediaProtocol.Hevc444);
    private readonly bool _capDeflate = connection.Capabilities.Contains("deflate");
    private readonly CaptureMetadataCodec.NativePointerDecoder _nativePointer = new();

    internal readonly record struct WaitOptions(bool RetryBusy, bool PollOutput, bool Hdr = false);

    internal void Run(Func<WaitOptions> prepare, Action repaintFrame, Action<MediaFrame> process,
        Action? beforeRead = null, int frameLimit = 0, Func<bool>? pollMarker = null)
    {
        int received = 0;
        while (!cancellation.IsCancellationRequested)
        {
            BeginRead();
            // Only the synthetic test enables asynchronous ROI sampling. Never
            // force a redraw or submit a second frame to complete the read.
            while (pollMarker?.Invoke() == true)
                if (cancellation.WaitHandle.WaitOne(1)) return;
            var options = prepare();
            bool draw = WaitForRedraw(options.RetryBusy, options.PollOutput, options.Hdr);
            if (cancellation.IsCancellationRequested) break;
            if (draw) repaintFrame();
            if (!_pending!.IsCompleted) continue;
            beforeRead?.Invoke();
            process(Take());
            if (frameLimit > 0 && ++received >= frameLimit) break;
        }
    }

    // Feed both rate controllers identical application-byte and timing units,
    // including media received while a topology or quality change is pending.
    internal static int RecordReceipt(MediaFrame frame, PipelineMetrics metrics)
    {
        int bytes = MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length;
        metrics.Traffic(bytes);
        metrics.Add("capture", frame.CaptureMicroseconds / 1000d);
        metrics.Add("encode", frame.EncodeMicroseconds / 1000d);
        return bytes;
    }

    internal void Validate(MediaFrame frame)
    {
        bool codecNegotiated = frame.Codec switch
        {
            MediaCodec.H264 => _capH264,
            MediaCodec.Hevc => _capHevc,
            MediaCodec.Av1 => _capAv1,
            MediaCodec.H264444 => _capH264444,
            MediaCodec.Hevc444 => _capHevc444,
            _ => _capDeflate
        };
        if (frame.HevcHdr && !connection.HevcHdrNegotiated || !codecNegotiated ||
            (frame.Codec == MediaCodec.DeflateBgraTiles && !connection.SupportsLosslessRgbTiles) ||
            (frame.Codec == MediaCodec.DeflateBgraDelta && !connection.SupportsLosslessRgbDelta))
            throw new InvalidDataException("Unnegotiated codec");
    }

    internal void ConfirmPath(MediaFrame frame, Func<Packet, bool> enqueue)
    {
        connection.ConfirmVideoPath(frame);
        if (connection.TakeRecoveredControlReady() is { } ready && !enqueue(ready))
            throw new IOException("QUIC control readiness could not be queued");
    }

    internal MediaFrame DecodePointer(MediaFrame frame)
    {
        var metadata = _nativePointer.Decode(frame.Metadata);
        return ReferenceEquals(metadata, frame.Metadata) ? frame : frame with { Metadata = metadata };
    }

    private void BeginRead()
    {
        if (_pending is not null) return;
        _pending = connection.Video.Read(cancellation);
        if (_pending.IsCompleted) _ready.Set();
        else _notification = _pending.ContinueWith(static (_, state) => ((AutoResetEvent)state!).Set(),
            _ready, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private bool WaitForRedraw(bool retryBusy, bool pollOutput, bool hdr = false)
    {
        _wake ??= [_ready, repaint, cancellation.WaitHandle];
        int signal = WaitHandle.WaitAny(_wake, retryBusy ? 12 : pollOutput ? 100 : hdr ? 1000 : Timeout.Infinite);
        return signal is 1 or WaitHandle.WaitTimeout;
    }

    private MediaFrame Take()
    {
        var frame = _pending!.GetAwaiter().GetResult();
        _notification?.GetAwaiter().GetResult();
        _pending = null;
        _notification = null;
        return frame;
    }

    public void Dispose()
    {
        try { _pending?.GetAwaiter().GetResult(); } catch (Exception) { }
        try { _notification?.GetAwaiter().GetResult(); }
        finally { _ready.Dispose(); }
    }
}
