namespace RelaxDesk.Core;

// The standby stream is already attached using the session's TCP media
// ticket. Exactly one read at a time enters this channel.
internal sealed class AutoFallbackVideoChannel(
    IVideoFrameChannel? initialUdp, IVideoFrameChannel tcp, Stream standby,
    Action closeUdp, Action<string?> reportFallback, bool allowRecovery = false, bool directTcpInitial = false,
    TcpVideoStandbyWriter? standbyWriter = null, Action? udpReadStopped = null) : IVideoFrameChannel
{
    Task<MediaFrame>? standbyFrame;
    IVideoFrameChannel? udp = initialUdp;
    TaskCompletionSource<IVideoFrameChannel> offered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<MediaFrame>? pendingRecovery;
    CancellationTokenSource? recoveryDeadline;
    long lastTcpSequence;
    long lastUdpSequence;
    int transportRevision;
    bool standbyUnavailable;

    public string TransportName => Volatile.Read(ref udp)?.TransportName ?? tcp.TransportName;
    public int TransportRevision => Volatile.Read(ref transportRevision);

    public bool StageRecovery(IVideoFrameChannel candidate) => allowRecovery && Volatile.Read(ref offered).TrySetResult(candidate);

    public Task Write(MediaFrame frame, CancellationToken cancellation) =>
        throw new NotSupportedException("Viewer fallback channel only receives media");

    public async Task<MediaFrame> Read(CancellationToken cancellation)
    {
        if (udp is null) return await ReadTcp(cancellation);
        if (standbyUnavailable) return await udp.Read(cancellation);
        bool initialDirectTcp = directTcpInitial && TransportRevision == 0;
        // This read spans multiple UDP frames and ends when the session closes the TCP stream.
        standbyFrame ??= Observe(tcp.Read(CancellationToken.None));
        var pendingStandby = standbyFrame;
        using var stopUdpRead = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var datagram = udp.Read(stopUdpRead.Token);
        string reason = "udp-host-fallback";
        bool viewerRequestedFallback = false;
        bool committedFallback = false;
        try
        {
            while (await Task.WhenAny(pendingStandby, datagram).WaitAsync(cancellation) == pendingStandby || pendingStandby.IsCompleted)
            {
                MediaFrame tcpFrame;
                try { tcpFrame = await pendingStandby; }
                catch (Exception error) when ((initialDirectTcp || standbyWriter is not null) && !cancellation.IsCancellationRequested &&
                    error is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    standbyUnavailable = true;
                    return await datagram;
                }
                if (tcpFrame.Sequence > lastUdpSequence) break;
                standbyFrame = pendingStandby = Observe(tcp.Read(CancellationToken.None));
            }
            if (!pendingStandby.IsCompleted)
            {
                try
                {
                    var frame = await datagram;
                    lastUdpSequence = frame.Sequence;
                    return frame;
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && (initialDirectTcp
                    ? error is IOException or ObjectDisposedException or System.Net.Sockets.SocketException
                    : QuicDatagramAttachment.Recoverable(error)))
                {
                    if (!pendingStandby.IsCompleted)
                    {
                        reason = error is DatagramSilenceException ? "udp-datagrams-silent" : "udp-interrupted";
                        viewerRequestedFallback = true;
                        await RequestFallback(cancellation);
                    }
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
                if (!viewerRequestedFallback && recovered.Sequence <= lastUdpSequence)
                {
                    standbyFrame = pendingStandby = Observe(tcp.Read(CancellationToken.None));
                    continue;
                }
                break;
            }
            if (!recovered.KeyFrame && recovered.Codec == MediaCodec.H264)
                throw new InvalidDataException("TCP fallback did not begin with a key frame");
            closeUdp();
            reportFallback(initialDirectTcp ? TcpVideoFallbackProtocol.Reason : reason);
            standbyFrame = null;
            lastTcpSequence = recovered.Sequence;
            Volatile.Write(ref udp, null);
            committedFallback = true;
            Interlocked.Increment(ref transportRevision);
            return recovered;
        }
        finally
        {
            stopUdpRead.Cancel();
            try { await datagram; }
            catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException) { }
            if (committedFallback) udpReadStopped?.Invoke();
        }
    }

    async Task<MediaFrame> ReadTcp(CancellationToken cancellation)
    {
        if (!allowRecovery && standbyFrame is null) return await tcp.Read(cancellation);
        standbyFrame ??= Observe(tcp.Read(CancellationToken.None));
        while (allowRecovery)
        {
            var offer = Volatile.Read(ref offered).Task;
            if (!offer.IsCompletedSuccessfully)
            {
                if (await Task.WhenAny(standbyFrame, offer).WaitAsync(cancellation) == standbyFrame)
                    break;
            }
            var candidate = await offer;
            recoveryDeadline ??= new CancellationTokenSource(QuicRecoveryProtocol.FirstFrameLimit);
            pendingRecovery ??= Observe(candidate.Read(recoveryDeadline.Token));
            if (await Task.WhenAny(pendingRecovery, standbyFrame).WaitAsync(cancellation) == standbyFrame) break;
            MediaFrame recovered;
            try { recovered = await pendingRecovery; }
            catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
            {
                (candidate as DatagramVideoChannel)?.ReportRecoveryRead(error is DatagramSilenceException ? "silent" :
                    error is OperationCanceledException ? "timeout" : "interrupted");
                ResetRecovery();
                closeUdp();
                await RequestFallback(cancellation);
                break;
            }
            pendingRecovery = null;
            if (recovered.Sequence <= lastTcpSequence || (recovered.Codec == MediaCodec.H264 && !recovered.KeyFrame)) continue;
            (candidate as DatagramVideoChannel)?.ReportRecoveryRead("selected");
            ResetRecovery();
            lastUdpSequence = recovered.Sequence;
            Volatile.Write(ref udp, candidate);
            Interlocked.Increment(ref transportRevision);
            reportFallback(null);
            return recovered;
        }

        var frame = await standbyFrame.WaitAsync(cancellation);
        standbyFrame = null;
        lastTcpSequence = frame.Sequence;
        return frame;
    }

    async Task RequestFallback(CancellationToken cancellation)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        request.CancelAfter(TimeSpan.FromSeconds(2));
        var packet = new Packet("media-fallback-v2");
        if (standbyWriter is null) await Wire.Write(standby, packet, request.Token);
        else await standbyWriter.Write(packet, request.Token);
    }

    void ResetRecovery()
    {
        pendingRecovery = null;
        recoveryDeadline?.Dispose();
        recoveryDeadline = null;
        Volatile.Write(ref offered, new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    static Task<MediaFrame> Observe(Task<MediaFrame> read)
    {
        _ = read.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return read;
    }
}
