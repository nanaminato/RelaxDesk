using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

// The standby stream is already attached using the session's TCP media
// ticket. Exactly one read at a time enters this channel.
internal sealed class AutoFallbackVideoChannel(
    IVideoFrameChannel? initialUdp, IVideoFrameChannel tcp, Stream standby,
    Action closeUdp, Action<string?> reportFallback, bool allowRecovery = false, bool directTcpInitial = false,
    TcpVideoStandbyWriter? standbyWriter = null, Action? udpReadStopped = null,
    Func<bool>? bootstrapStalled = null, bool requireStandby = false,
    Action<string>? diagnostic = null) : IVideoFrameChannel
{
    private Task<MediaFrame>? _standbyFrame;
    private IVideoFrameChannel? _udp = initialUdp;
    private sealed record Offer(IVideoFrameChannel Channel, long Sequence, CancellationTokenSource Deadline, CancellationToken RouteLost);
    private CancellationToken _activeRouteLost;
    private long _activeSequence, _lastStaged;
    private readonly Lock _stageLock = new();
    private TaskCompletionSource<Offer> _offered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<MediaFrame>? _pendingRecovery;
    private CancellationTokenSource? _recoveryDeadline;
    private long _lastTcpSequence;
    private long _lastUdpSequence;
    private int _initialKeyBytes;
    private long _initialKeyProgress;

    private void RecordInitialKey(int bytes)
    {
        Volatile.Write(ref _initialKeyBytes, bytes);
        Volatile.Write(ref _initialKeyProgress, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    // Only an advancing, validated first AVC key may outlive the regular
    // standby wait. Never extend a live path switch or a recovered route.
    internal static TimeSpan InitialKeyGrace(int bytes, TimeSpan idle, TimeSpan elapsed)
    {
        if (bytes < 16 * 1024) return TimeSpan.Zero;
        var remaining = TimeSpan.FromSeconds(10) - elapsed;
        var progress = TimeSpan.FromSeconds(3) - idle;
        if (remaining <= TimeSpan.Zero || progress <= TimeSpan.Zero) return TimeSpan.Zero;
        return remaining < progress ? remaining : progress;
    }

    private int _transportRevision;
    private bool _standbyUnavailable;
    private TaskCompletionSource _bootstrapWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _udpReadStop;
    private CancellationToken _udpReadStopCancellation;
    private CancellationToken _udpReadStopRouteLost;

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

    // Read by the same media reader that commits the change after a fresh standby key frame.
    internal (long Attempt, long Started)? LastFallback { get; private set; }

    public bool StageRecovery(IVideoFrameChannel candidate, long sequence, CancellationToken routeLost = default)
    {
        lock (_stageLock)
        {
            if (!allowRecovery || sequence <= _lastStaged || Volatile.Read(ref _udp) is not null)
                return false;
            _lastStaged = sequence;
            var deadline = CancellationTokenSource.CreateLinkedTokenSource(routeLost);
            deadline.CancelAfter(QuicRecoveryProtocol.FirstFrameLimit);
            if (Volatile.Read(ref _offered).TrySetResult(new(candidate, sequence, deadline, routeLost))) return true;
            deadline.Dispose();
            return false;
        }
    }

    public Task Write(MediaFrame frame, CancellationToken cancellation) =>
        throw new NotSupportedException("Viewer fallback channel only receives media");

    public async Task<MediaFrame> Read(CancellationToken cancellation)
    {
        if (_udp is null) return await ReadTcp(cancellation);
        if (_standbyUnavailable) return await _udp.Read(cancellation);
        bool initialDirectTcp = directTcpInitial && TransportRevision == 0;
        // This read spans multiple UDP frames and ends when the session closes the TCP stream.
        _standbyFrame ??= Observe(!initialDirectTcp && TransportRevision == 0 && _lastUdpSequence == 0 &&
            tcp is TcpTlsVideoChannel tls ? tls.ReadInitialStandby(RecordInitialKey) : tcp.Read(CancellationToken.None));
        var pendingStandby = _standbyFrame;
        if (_udpReadStop is null || _udpReadStop.IsCancellationRequested ||
            _udpReadStopCancellation != cancellation || _udpReadStopRouteLost != _activeRouteLost)
        {
            _udpReadStop?.Dispose();
            _udpReadStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _activeRouteLost);
            _udpReadStopCancellation = cancellation;
            _udpReadStopRouteLost = _activeRouteLost;
        }
        var stopUdpRead = _udpReadStop;
        var datagram = _udp.Read(stopUdpRead.Token);
        if (!pendingStandby.IsCompleted && datagram.IsCompletedSuccessfully && !_activeRouteLost.IsCancellationRequested)
        {
            var fastFrame = datagram.Result;
            if (_udp is not DatagramVideoChannel { PreferReliableMedia: true } &&
                (initialDirectTcp || MediaProtocol.CanStartPath(fastFrame) || bootstrapStalled?.Invoke() != true))
            {
                _lastUdpSequence = fastFrame.Sequence;
                return fastFrame;
            }
        }
        string reason = "udp-host-fallback";
        bool committedFallback = false;
        long fallbackStarted = 0;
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
                catch (Exception error) when (!requireStandby && (initialDirectTcp || standbyWriter is not null) && !cancellation.IsCancellationRequested &&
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
                fallbackStarted = await RequestFallback(_activeSequence, cancellation);
            }
            else if (!pendingStandby.IsCompleted)
            {
                try
                {
                    var frame = await datagram;
                    _activeRouteLost.ThrowIfCancellationRequested();
                    _lastUdpSequence = frame.Sequence;
                    if (_udp is DatagramVideoChannel { PreferReliableMedia: true })
                        reason = "udp-persistent-loss";
                    else if (!initialDirectTcp && !MediaProtocol.CanStartPath(frame) && bootstrapStalled?.Invoke() == true)
                        reason = "udp-bootstrap-stalled";
                    else return frame;
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && (initialDirectTcp
                    ? error is IOException or ObjectDisposedException or System.Net.Sockets.SocketException
                    : QuicDatagramAttachment.Recoverable(error)))
                {
                    reason = error is DatagramSilenceException ? "udp-datagrams-silent" : "udp-interrupted";
                    if (!initialDirectTcp)
                        diagnostic?.Invoke($"quic_receive_failed attempt={_activeSequence} type={error.GetType().Name} route_lost={_activeRouteLost.IsCancellationRequested}");
                }
                if (!pendingStandby.IsCompleted)
                {
                    fallbackStarted = await RequestFallback(_activeSequence, cancellation);
                }
            }

            // Host-initiated fallback has no local request. Time from observing the standby frame.
            if (fallbackStarted == 0) fallbackStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var recovered = await ReadStandbyStart(_activeSequence, _lastUdpSequence, cancellation);
            closeUdp();
            reportFallback(initialDirectTcp ? TcpVideoFallbackProtocol.Reason : reason);
            _standbyFrame = null;
            _lastTcpSequence = recovered.Sequence;
            LastFallback = (_activeSequence, fallbackStarted);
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
            if (committedFallback || stopUdpRead.IsCancellationRequested)
            {
                if (ReferenceEquals(_udpReadStop, stopUdpRead)) _udpReadStop = null;
                stopUdpRead.Dispose();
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
            var staged = await offer;
            var candidate = staged.Channel;
            _recoveryDeadline ??= staged.Deadline;
            _pendingRecovery ??= Observe(candidate.Read(_recoveryDeadline.Token));
            if (await Task.WhenAny(_pendingRecovery, _standbyFrame).WaitAsync(cancellation) == _standbyFrame) break;
            MediaFrame recovered;
            try
            {
                recovered = await _pendingRecovery;
                _recoveryDeadline.Token.ThrowIfCancellationRequested();
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
            {
                (candidate as DatagramVideoChannel)?.ReportRecoveryRead(error is DatagramSilenceException ? "silent" :
                    error is OperationCanceledException ? "timeout" : "interrupted");
                ResetRecovery();
                closeUdp();
                await RequestFallback(staged.Sequence, cancellation);
                var resumed = await ReadStandbyStart(staged.Sequence, _lastTcpSequence, cancellation);
                _standbyFrame = null;
                _lastTcpSequence = resumed.Sequence;
                return resumed;
            }
            _pendingRecovery = null;
            if (recovered.Sequence <= _lastTcpSequence || !MediaProtocol.CanStartPath(recovered)) continue;
            (candidate as DatagramVideoChannel)?.ReportRecoveryRead("selected");
            lock (_stageLock)
            {
                ResetRecovery();
                _lastUdpSequence = recovered.Sequence;
                _activeSequence = staged.Sequence;
                _activeRouteLost = staged.RouteLost;
                Volatile.Write(ref _udp, candidate);
            }
            Interlocked.Increment(ref _transportRevision);
            reportFallback(null);
            return recovered;
        }

        var frame = await _standbyFrame.WaitAsync(cancellation);
        _standbyFrame = null;
        _lastTcpSequence = frame.Sequence;
        return frame;
    }

    // The Host may have already switched by the time a candidate's first read
    // fails. Both failure paths need a fresh starting frame on the standby stream.
    private async Task<MediaFrame> ReadStandbyStart(long sequence, long lastFrame, CancellationToken cancellation)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var remaining = TimeSpan.FromSeconds(5) - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) throw new IOException("No fresh TCP fallback key frame");
            var pending = _standbyFrame ??= Observe(tcp.Read(CancellationToken.None));
            MediaFrame frame;
            while (true)
            {
                try { frame = await pending.WaitAsync(remaining, cancellation); break; }
                catch (TimeoutException error)
                {
                    // A validated RGB body has independent progress and total deadlines.
                    if (pending.IsCompleted || tcp is TcpTlsVideoChannel { ReadingLossless: true })
                    {
                        frame = await pending.WaitAsync(cancellation);
                        break;
                    }
                    long progress = Volatile.Read(ref _initialKeyProgress);
                    if (progress != 0 && lastFrame == 0 && sequence == 0 && TransportRevision == 0)
                    {
                        int bytes = Volatile.Read(ref _initialKeyBytes);
                        var idle = System.Diagnostics.Stopwatch.GetElapsedTime(progress);
                        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                        remaining = InitialKeyGrace(bytes, idle, elapsed);
                        diagnostic?.Invoke($"media_fallback phase=initial_key bytes={bytes} idle_ms={(long)idle.TotalMilliseconds} wait_ms={(long)elapsed.TotalMilliseconds}");
                        if (remaining > TimeSpan.Zero) continue;
                    }
                    throw new IOException("TCP fallback did not receive a frame before the deadline", error);
                }
            }
            if (frame.Sequence > lastFrame && MediaProtocol.CanStartPath(frame))
            {
                diagnostic?.Invoke($"media_fallback phase=decodable sequence={sequence} frame={frame.Sequence} wait_ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
                return frame;
            }
            _standbyFrame = null;
        }
    }

    private async Task<long> RequestFallback(long sequence, CancellationToken cancellation)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        diagnostic?.Invoke($"media_fallback phase=detected sequence={sequence}");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        request.CancelAfter(TimeSpan.FromSeconds(2));
        var packet = QuicRecoveryProtocol.Fallback(sequence);
        if (standbyWriter is null) await Wire.Write(standby, packet, request.Token);
        else await standbyWriter.Write(packet, request.Token);
        diagnostic?.Invoke($"media_fallback phase=request_written sequence={sequence} elapsed_ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
        return started;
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
