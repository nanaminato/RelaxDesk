using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

// Forwards opaque encrypted UDP between a loopback viewer and host.
internal sealed class UdpLossRelay : IAsyncDisposable
{
    sealed record DownstreamProfile(TimeSpan Delay, int DropEvery, double LossProbability, NetworkImpairmentRelay.SharedBudget? Budget);
    readonly record struct DelayedDatagram(byte[] Bytes, IPEndPoint Viewer, long ReadyAt,
        NetworkImpairmentRelay.SharedBudget? Budget);
    readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    readonly CancellationTokenSource lifetime = new();
    readonly Task forward;
    readonly Task? delayedForward;
    readonly Channel<DelayedDatagram>? delayed;
    const int ProfileLossSeed = 8402;
    readonly Random profileLoss = new(ProfileLossSeed);
    DownstreamProfile profile;
    volatile bool shaping;
    NetworkImpairmentRelay.SharedBudget? sharedDownstream;
    long downstreamBytes;
    int sent;
    int dropped;
    int delayQueueDrops;
    int shaped;
    int reorderedPairs;

    public const int ShapedBytesPerSecond = 512 * 1024;

    public UdpLossRelay(IPEndPoint host, TimeSpan downstreamDelay = default, bool queueDownstream = false)
    {
        profile = new(downstreamDelay, 0, 0, null);
        if (queueDownstream || downstreamDelay > TimeSpan.Zero)
        {
            delayed = Channel.CreateBounded<DelayedDatagram>(new BoundedChannelOptions(128)
            {
                SingleReader = true,
                SingleWriter = true
            });
            delayedForward = SendDelayed();
        }
        forward = Forward(host);
    }

    public IPEndPoint Endpoint => (IPEndPoint)socket.Client.LocalEndPoint!;
    public int Dropped => Volatile.Read(ref dropped);
    public int DelayQueueDrops => Volatile.Read(ref delayQueueDrops);
    public int Shaped => Volatile.Read(ref shaped);
    public int ReorderedPairs => Volatile.Read(ref reorderedPairs);
    public long DownstreamBytes => Interlocked.Read(ref downstreamBytes);
    public void EnableLoss(int every = 4) => SetDownstreamLoss(every);
    public void DisableLoss() => SetDownstreamLoss(0);
    void SetDownstreamLoss(int every) => Volatile.Write(ref profile, Volatile.Read(ref profile) with { DropEvery = every });

    public void ConfigureDownstream(TimeSpan delay, double lossProbability = 0, NetworkImpairmentRelay.SharedBudget? budget = null)
    {
        if (delayed is null) throw new InvalidOperationException("Changing the downstream profile requires a bounded downstream queue");
        if (delay < TimeSpan.Zero || delay > TimeSpan.FromMilliseconds(250))
            throw new ArgumentOutOfRangeException(nameof(delay));
        if (!double.IsFinite(lossProbability) || lossProbability is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(lossProbability));
        Volatile.Write(ref profile, new(delay, 0, lossProbability, budget));
    }
    public void EnableShaping(NetworkImpairmentRelay.SharedBudget? budget = null)
    {
        sharedDownstream = budget;
        shaping = true;
    }

    async Task Forward(IPEndPoint host)
    {
        IPEndPoint? viewer = null;
        byte[]? held = null;
        var ct = lifetime.Token;
        async Task SendDownstream(byte[] bytes, IPEndPoint peer)
        {
            if (shaping && sharedDownstream is { } budget) await budget.Pace(bytes.Length, ct);
            await socket.SendAsync(bytes, peer, ct);
            Interlocked.Add(ref downstreamBytes, bytes.Length);
        }
        try
        {
            while (true)
            {
                UdpReceiveResult packet;
                try { packet = await socket.ReceiveAsync(ct); }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // Windows can report an ICMP port-unreachable for a late send to a closing peer.
                    continue;
                }
                if (packet.RemoteEndPoint.Equals(host))
                {
                    if (viewer is null) continue;
                    var active = Volatile.Read(ref profile);
                    int loss = active.DropEvery;
                    if (loss > 0 && ++sent % loss == 0 ||
                        active.LossProbability > 0 && profileLoss.NextDouble() < active.LossProbability)
                    {
                        Interlocked.Increment(ref dropped);
                        continue;
                    }
                    if (delayed is not null)
                    {
                        long readyAt = Stopwatch.GetTimestamp() + (long)(active.Delay.TotalSeconds * Stopwatch.Frequency);
                        if (!delayed.Writer.TryWrite(new(packet.Buffer, viewer, readyAt, active.Budget)))
                            Interlocked.Increment(ref delayQueueDrops);
                        continue;
                    }
                    if (shaping)
                    {
                        int ordinal = Interlocked.Increment(ref shaped);
                        double delayMs = sharedDownstream is null ? Math.Ceiling(packet.Buffer.Length * 1000d / ShapedBytesPerSecond) : 0;
                        if (ordinal % 8 == 0) delayMs += ordinal % 16 == 0 ? 20 : 8;
                        await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct);
                        if (held is null && ordinal % 10 == 0)
                        {
                            held = packet.Buffer;
                            continue;
                        }
                    }
                    await SendDownstream(packet.Buffer, viewer);
                    if (held is not null)
                    {
                        await SendDownstream(held, viewer);
                        held = null;
                        Interlocked.Increment(ref reorderedPairs);
                    }
                }
                else
                {
                    viewer ??= packet.RemoteEndPoint;
                    if (viewer.Equals(packet.RemoteEndPoint))
                        await socket.SendAsync(packet.Buffer, host, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    async Task SendDelayed()
    {
        var ct = lifetime.Token;
        try
        {
            await foreach (var packet in delayed!.Reader.ReadAllAsync(ct))
            {
                var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), packet.ReadyAt);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
                // Keep the upstream receive loop available for QUIC acknowledgements.
                if (packet.Budget is { } budget) await budget.Pace(packet.Bytes.Length, ct);
                await socket.SendAsync(packet.Bytes, packet.Viewer, ct);
                Interlocked.Add(ref downstreamBytes, packet.Bytes.Length);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        try { await Task.WhenAll(forward, delayedForward ?? Task.CompletedTask); }
        finally { socket.Dispose(); lifetime.Dispose(); }
    }
}
