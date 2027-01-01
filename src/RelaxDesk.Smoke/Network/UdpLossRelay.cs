using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

// Forwards opaque encrypted UDP between a loopback viewer and host.
namespace RelaxDesk.Smoke.Network;

internal sealed class UdpLossRelay : IAsyncDisposable
{
    private sealed record DownstreamProfile(TimeSpan Delay, int DropEvery, double LossProbability, NetworkImpairmentRelay.SharedBudget? Budget);

    private readonly record struct DelayedDatagram(byte[] Bytes, IPEndPoint Viewer, long QueuedAt, long ReadyAt,
        NetworkImpairmentRelay.SharedBudget? Budget);

    private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _forward;
    private readonly Task? _delayedForward;
    private readonly Channel<DelayedDatagram>? _delayed;
    private const int ProfileLossSeed = 8402;
    private readonly Random _profileLoss = new(ProfileLossSeed);
    private DownstreamProfile _profile;
    private volatile bool _shaping;
    private NetworkImpairmentRelay.SharedBudget? _sharedDownstream;
    private long _downstreamBytes, _charged, _upstream, _delayTicks, _delayedPackets, _received;
    public long ChargedBytes => Interlocked.Read(ref _charged);
    public long UpstreamBytes => Interlocked.Read(ref _upstream);
    public long ReceivedPackets => Interlocked.Read(ref _received);
    public long DelayedPackets => Interlocked.Read(ref _delayedPackets);
    public double QueueMs => Interlocked.Read(ref _delayTicks) * 1000d / Stopwatch.Frequency;
    private int _sent;
    private int _dropped;
    private int _delayQueueDrops;
    private int _shaped;
    private int _reorderedPairs;

    public const int ShapedBytesPerSecond = 512 * 1024;

    public UdpLossRelay(IPEndPoint host, TimeSpan downstreamDelay = default, bool queueDownstream = false)
    {
        Host = host;
        _profile = new(downstreamDelay, 0, 0, null);
        if (queueDownstream || downstreamDelay > TimeSpan.Zero)
        {
            _delayed = Channel.CreateBounded<DelayedDatagram>(new BoundedChannelOptions(128)
            {
                SingleReader = true,
                SingleWriter = true
            });
            _delayedForward = SendDelayed();
        }
        _forward = Forward(host);
    }

    public IPEndPoint Host { get; }
    public IPEndPoint Endpoint => (IPEndPoint)_socket.Client.LocalEndPoint!;
    public int Dropped => Volatile.Read(ref _dropped);
    public int DelayQueueDrops => Volatile.Read(ref _delayQueueDrops);
    public int Shaped => Volatile.Read(ref _shaped);
    public int ReorderedPairs => Volatile.Read(ref _reorderedPairs);
    public long DownstreamBytes => Interlocked.Read(ref _downstreamBytes);
    public void EnableLoss(int every = 4) => SetDownstreamLoss(every);
    public void DisableLoss() => SetDownstreamLoss(0);
    private void SetDownstreamLoss(int every) => Volatile.Write(ref _profile, Volatile.Read(ref _profile) with { DropEvery = every });

    public void ConfigureDownstream(TimeSpan delay, double lossProbability = 0, NetworkImpairmentRelay.SharedBudget? budget = null)
    {
        if (_delayed is null) throw new InvalidOperationException("Changing the downstream profile requires a bounded downstream queue");
        if (delay < TimeSpan.Zero || delay > TimeSpan.FromMilliseconds(250))
            throw new ArgumentOutOfRangeException(nameof(delay));
        if (!double.IsFinite(lossProbability) || lossProbability is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(lossProbability));
        Volatile.Write(ref _profile, new(delay, 0, lossProbability, budget));
    }
    public void EnableShaping(NetworkImpairmentRelay.SharedBudget? budget = null)
    {
        _sharedDownstream = budget;
        _shaping = true;
    }

    private async Task Forward(IPEndPoint host)
    {
        IPEndPoint? viewer = null;
        byte[]? held = null;
        var ct = _lifetime.Token;
        async Task SendDownstream(byte[] bytes, IPEndPoint peer)
        {
            if (_shaping && _sharedDownstream is { } budget) await budget.Pace(bytes.Length, ct);
            await _socket.SendAsync(bytes, peer, ct);
            Interlocked.Add(ref _downstreamBytes, bytes.Length);
        }
        try
        {
            while (true)
            {
                UdpReceiveResult packet;
                try { packet = await _socket.ReceiveAsync(ct); }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // Windows can report an ICMP port-unreachable for a late send to a closing peer.
                    continue;
                }
                if (packet.RemoteEndPoint.Equals(host))
                {
                    if (viewer is null) continue;
                    Interlocked.Increment(ref _received);
                    var active = Volatile.Read(ref _profile);
                    int loss = active.DropEvery;
                    if (loss > 0 && ++_sent % loss == 0 ||
                        active.LossProbability > 0 && _profileLoss.NextDouble() < active.LossProbability)
                    {
                        Interlocked.Increment(ref _dropped);
                        continue;
                    }
                    if (_delayed is not null)
                    {
                        long queuedAt = Stopwatch.GetTimestamp();
                        long readyAt = queuedAt + (long)(active.Delay.TotalSeconds * Stopwatch.Frequency);
                        if (!_delayed.Writer.TryWrite(new(packet.Buffer, viewer, queuedAt, readyAt, active.Budget)))
                            Interlocked.Increment(ref _delayQueueDrops);
                        continue;
                    }
                    if (_shaping)
                    {
                        int ordinal = Interlocked.Increment(ref _shaped);
                        double delayMs = _sharedDownstream is null ? Math.Ceiling(packet.Buffer.Length * 1000d / ShapedBytesPerSecond) : 0;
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
                        Interlocked.Increment(ref _reorderedPairs);
                    }
                }
                else
                {
                    viewer ??= packet.RemoteEndPoint;
                    if (viewer.Equals(packet.RemoteEndPoint))
                    {
                        await _socket.SendAsync(packet.Buffer, host, ct);
                        Interlocked.Add(ref _upstream, packet.Buffer.Length);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task SendDelayed()
    {
        var ct = _lifetime.Token;
        try
        {
            await foreach (var packet in _delayed!.Reader.ReadAllAsync(ct))
            {
                var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), packet.ReadyAt);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
                // Keep the upstream receive loop available for QUIC acknowledgements.
                if (packet.ReadyAt > packet.QueuedAt)
                {
                    Interlocked.Add(ref _delayTicks, Stopwatch.GetTimestamp() - packet.QueuedAt);
                    Interlocked.Increment(ref _delayedPackets);
                }
                if (packet.Budget is { } budget)
                {
                    await budget.Pace(packet.Bytes.Length, ct);
                    Interlocked.Add(ref _charged, packet.Bytes.Length);
                }
                await _socket.SendAsync(packet.Bytes, packet.Viewer, ct);
                Interlocked.Add(ref _downstreamBytes, packet.Bytes.Length);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        try { await Task.WhenAll(_forward, _delayedForward ?? Task.CompletedTask); }
        finally { _socket.Dispose(); _lifetime.Dispose(); }
    }
}