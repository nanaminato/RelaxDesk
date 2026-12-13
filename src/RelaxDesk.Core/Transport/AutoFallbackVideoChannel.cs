using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

// The standby stream is already attached using the session's TCP media
// ticket. Exactly one read at a time enters this channel.
internal sealed class AutoFallbackVideoChannel(
    IVideoFrameChannel? initialUdp, IVideoFrameChannel tcp, Stream standby,
    Action closeUdp, Action<string?> reportFallback, bool allowRecovery = false, bool directTcpInitial = false,
    TcpVideoStandbyWriter? standbyWriter = null, Action? udpReadStopped = null,
    Func<bool>? bootstrapStalled = null) : IVideoFrameChannel
{
    private Task<MediaFrame>? _standbyFrame;
    private IVideoFrameChannel? _udp = initialUdp;
    private TaskCompletionSource<IVideoFrameChannel> _offered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<MediaFrame>? _pendingRecovery;
    private CancellationTokenSource? _recoveryDeadline;
    private long _lastTcpSequence;
    private long _lastUdpSequence;
    private int _transportRevision;
    private bool _standbyUnavailable;
    private TaskCompletionSource _bootstrapWake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Reuse the viewer's existing foreground probe tick. A stalled decoder
    // can wait indefinitely for a complete delta to trigger the read-side test.
    internal void PollBootstrap()
    {
        var wake = Volatile.Read(ref _bootstrapWake);
        if (Volatile.Read(ref _udp) is not null && !(directTcpInitial && TransportRevision == 0) &&
            bootstrapStalled?.Invoke() == true) wake.TrySetResult();
    }

    public string TransportName => Volatile.Read(ref _udp)?.TransportName ?? tcp.TransportName;
    public int TransportRevision => Volatile.Read(ref _transportRevision);

    public bool StageRecovery(IVideoFrameChannel candidate) => allowRecovery && Volatile.Read(ref _offered).TrySetResult(candidate);

    public Task Write(MediaFrame frame, CancellationToken cancellation) =>
        throw new NotSupportedException("Viewer fallback channel only receives media");

    public async Task<MediaFrame> Read(CancellationToken cancellation)
    {
        if (_udp is null) return await ReadTcp(cancellation);
        if (_standbyUnavailable) return await _udp.Read(cancellation);
        bool initialDirectTcp = directTcpInitial && TransportRevision == 0;
        // This read spans multiple UDP frames and ends when the session closes the TCP stream.
        _standbyFrame ??= Observe(tcp.Read(CancellationToken.None));
        var pendingStandby = _standbyFrame;
        using var stopUdpRead = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var datagram = _udp.Read(stopUdpRead.Token);
        string reason = "udp-host-fallback";
        bool viewerRequestedFallback = false;
        bool committedFallback = false;
        try
        {
            bool bootstrapTimeout = false;
            while (!pendingStandby.IsCompleted && !datagram.IsCompleted)
            {
                var wake = Volatile.Read(ref _bootstrapWake);
                if (initialDirectTcp || bootstrapStalled is null)
                    await Task.WhenAny(pendingStandby, datagram).WaitAsync(cancellation);
                else
                    await Task.WhenAny(pendingStandby, datagram, wake.Task).WaitAsync(cancellation);
                if (wake.Task.IsCompleted)
                {
                    Volatile.Write(ref _bootstrapWake, new(TaskCreationOptions.RunContinuationsAsynchronously));
                    bootstrapTimeout = !datagram.IsCompleted && bootstrapStalled?.Invoke() == true;
                }
                if (bootstrapTimeout) break;
            }
            while (pendingStandby.IsCompleted)
            {
                MediaFrame tcpFrame;
                try { tcpFrame = await pendingStandby; }
                catch (Exception error) when ((initialDirectTcp || standbyWriter is not null) && !cancellation.IsCancellationRequested &&
                    error is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    _standbyUnavailable = true;
                    return await datagram;
                }
                if (tcpFrame.Sequence > _lastUdpSequence) break;
                _standbyFrame = pendingStandby = Observe(tcp.Read(CancellationToken.None));
                if (!datagram.IsCompleted && !bootstrapTimeout)
                {
                    var wake = Volatile.Read(ref _bootstrapWake);
                    if (initialDirectTcp || bootstrapStalled is null)
                        await Task.WhenAny(pendingStandby, datagram).WaitAsync(cancellation);
                    else
                        await Task.WhenAny(pendingStandby, datagram, wake.Task).WaitAsync(cancellation);
                    if (wake.Task.IsCompleted)
                    {
                        Volatile.Write(ref _bootstrapWake, new(TaskCreationOptions.RunContinuationsAsynchronously));
                        bootstrapTimeout = !datagram.IsCompleted && bootstrapStalled?.Invoke() == true;
                    }
                }
            }
            if (bootstrapTimeout && !pendingStandby.IsCompleted && !datagram.IsCompleted)
            {
                reason = "udp-bootstrap-timeout";
                viewerRequestedFallback = true;
                await RequestFallback(cancellation);
            }
            else if (!pendingStandby.IsCompleted)
            {
                try
                {
                    var frame = await datagram;
                    _lastUdpSequence = frame.Sequence;
                    if (initialDirectTcp || MediaProtocol.CanStartPath(frame) || bootstrapStalled?.Invoke() != true)
                        return frame;
                    reason = "udp-bootstrap-stalled";
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && (initialDirectTcp
                    ? error is IOException or ObjectDisposedException or System.Net.Sockets.SocketException
                    : QuicDatagramAttachment.Recoverable(error)))
                {
                    reason = error is DatagramSilenceException ? "udp-datagrams-silent" : "udp-interrupted";
                }
                if (!pendingStandby.IsCompleted)
                {
                    viewerRequestedFallback = true;
                    await RequestFallback(cancellation);
                }
            }

            long fallbackStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            MediaFrame recovered;
            while (true)
            {
                TimeSpan remaining = TimeSpan.FromSeconds(5) - System.Diagnostics.Stopwatch.GetElapsedTime(fallbackStarted);
                try { recovered = await pendingStandby.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, cancellation); }
                catch (TimeoutException error)
                {
                    if (!pendingStandby.IsCompleted && tcp is not TcpTlsVideoChannel { ReadingLossless: true })
                        throw new IOException("TCP fallback did not receive a frame before the deadline", error);
                    // The validated RGB header arrived. Body reads now enforce both
                    // a progress deadline and a total frame deadline on the TCP channel.
                    recovered = await pendingStandby.WaitAsync(cancellation);
                }
                if (!viewerRequestedFallback && recovered.Sequence <= _lastUdpSequence)
                {
                    _standbyFrame = pendingStandby = Observe(tcp.Read(CancellationToken.None));
                    continue;
                }
                break;
            }
            if (!MediaProtocol.CanStartPath(recovered))
                throw new InvalidDataException("TCP fallback did not begin with a key frame");
            closeUdp();
            reportFallback(initialDirectTcp ? TcpVideoFallbackProtocol.Reason : reason);
            _standbyFrame = null;
            _lastTcpSequence = recovered.Sequence;
            Volatile.Write(ref _udp, null);
            committedFallback = true;
            Interlocked.Increment(ref _transportRevision);
            return recovered;
        }
        finally
        {
            if (!datagram.IsCompleted)
            {
                stopUdpRead.Cancel();
                try { await datagram; }
                catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException) { }
            }
            if (committedFallback) udpReadStopped?.Invoke();
        }
    }

    private async Task<MediaFrame> ReadTcp(CancellationToken cancellation)
    {
        if (!allowRecovery && _standbyFrame is null) return await tcp.Read(cancellation);
        _standbyFrame ??= Observe(tcp.Read(CancellationToken.None));
        while (allowRecovery)
        {
            var offer = Volatile.Read(ref _offered).Task;
            if (!offer.IsCompletedSuccessfully)
            {
                if (await Task.WhenAny(_standbyFrame, offer).WaitAsync(cancellation) == _standbyFrame)
                    break;
            }
            var candidate = await offer;
            _recoveryDeadline ??= new CancellationTokenSource(QuicRecoveryProtocol.FirstFrameLimit);
            _pendingRecovery ??= Observe(candidate.Read(_recoveryDeadline.Token));
            if (await Task.WhenAny(_pendingRecovery, _standbyFrame).WaitAsync(cancellation) == _standbyFrame) break;
            MediaFrame recovered;
            try { recovered = await _pendingRecovery; }
            catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
            {
                (candidate as DatagramVideoChannel)?.ReportRecoveryRead(error is DatagramSilenceException ? "silent" :
                    error is OperationCanceledException ? "timeout" : "interrupted");
                ResetRecovery();
                closeUdp();
                await RequestFallback(cancellation);
                break;
            }
            _pendingRecovery = null;
            if (recovered.Sequence <= _lastTcpSequence || !MediaProtocol.CanStartPath(recovered)) continue;
            (candidate as DatagramVideoChannel)?.ReportRecoveryRead("selected");
            ResetRecovery();
            _lastUdpSequence = recovered.Sequence;
            Volatile.Write(ref _udp, candidate);
            Interlocked.Increment(ref _transportRevision);
            reportFallback(null);
            return recovered;
        }

        var frame = await _standbyFrame.WaitAsync(cancellation);
        _standbyFrame = null;
        _lastTcpSequence = frame.Sequence;
        return frame;
    }

    private async Task RequestFallback(CancellationToken cancellation)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        request.CancelAfter(TimeSpan.FromSeconds(2));
        var packet = new Packet("media-fallback-v2");
        if (standbyWriter is null) await Wire.Write(standby, packet, request.Token);
        else await standbyWriter.Write(packet, request.Token);
    }

    private void ResetRecovery()
    {
        _pendingRecovery = null;
        _recoveryDeadline?.Dispose();
        _recoveryDeadline = null;
        Volatile.Write(ref _offered, new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private static Task<MediaFrame> Observe(Task<MediaFrame> read)
    {
        _ = read.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return read;
    }
}
