using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

// Test-only propagation delay on a nominated loopback path. Each direction has
// a separate bounded queue so delay does not serialize the packet send rate.
namespace RelaxDesk.Tests.Transport;

internal sealed class DelayedDatagramHop : IAsyncDisposable
{
    private readonly record struct Delivery(byte[] Data, IPEndPoint Destination, long ReceivedAt, TimeSpan Delay);

    private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private int _delayMilliseconds;
    private int _delayedDownstream, _delayedUpstream, _dropped;
    private int _downstreamLossInterval, _injectedDownstreamDrops;

    public DelayedDatagramHop(IPEndPoint host) => _worker = Forward(host);
    public IPEndPoint Endpoint => (IPEndPoint)_socket.Client.LocalEndPoint!;
    public void SetDelay(int milliseconds) => Volatile.Write(ref _delayMilliseconds, milliseconds);
    public void SetDownstreamLossInterval(int interval) => Volatile.Write(ref _downstreamLossInterval, interval);
    public int DelayedDownstream => Volatile.Read(ref _delayedDownstream);
    public int DelayedUpstream => Volatile.Read(ref _delayedUpstream);
    public int Dropped => Volatile.Read(ref _dropped);
    public int InjectedDownstreamDrops => Volatile.Read(ref _injectedDownstreamDrops);

    private async Task Forward(IPEndPoint host)
    {
        var incoming = NewQueue();
        var outgoing = NewQueue();
        var down = Deliver(incoming.Reader, downstream: true);
        var up = Deliver(outgoing.Reader, downstream: false);
        try
        {
            IPEndPoint? viewer = null;
            int downstreamSinceDrop = 0;
            while (true)
            {
                UdpReceiveResult packet;
                try { packet = await _socket.ReceiveAsync(_stop.Token); }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset) { continue; }
                long now = Stopwatch.GetTimestamp();
                var delay = TimeSpan.FromMilliseconds(Volatile.Read(ref _delayMilliseconds));
                if (packet.RemoteEndPoint.Equals(host))
                {
                    int lossInterval = Volatile.Read(ref _downstreamLossInterval);
                    if (lossInterval > 0 && ++downstreamSinceDrop == lossInterval)
                    {
                        downstreamSinceDrop = 0;
                        Interlocked.Increment(ref _injectedDownstreamDrops);
                        continue;
                    }
                    if (viewer is not null && !incoming.Writer.TryWrite(new(packet.Buffer, viewer, now, delay)))
                        Interlocked.Increment(ref _dropped);
                }
                else
                {
                    viewer ??= packet.RemoteEndPoint;
                    if (packet.RemoteEndPoint.Equals(viewer) && !outgoing.Writer.TryWrite(new(packet.Buffer, host, now, delay)))
                        Interlocked.Increment(ref _dropped);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            incoming.Writer.TryComplete();
            outgoing.Writer.TryComplete();
            await Task.WhenAll(down, up);
        }
    }

    private static Channel<Delivery> NewQueue() => Channel.CreateBounded<Delivery>(new BoundedChannelOptions(512)
    {
        SingleReader = true, SingleWriter = true
    });

    private async Task Deliver(ChannelReader<Delivery> reader, bool downstream)
    {
        try
        {
            await foreach (var packet in reader.ReadAllAsync(_stop.Token))
            {
                var remaining = packet.Delay - Stopwatch.GetElapsedTime(packet.ReceivedAt);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, _stop.Token);
                await _socket.SendAsync(packet.Data.AsMemory(), packet.Destination, _stop.Token);
                if (packet.Delay > TimeSpan.Zero && Stopwatch.GetElapsedTime(packet.ReceivedAt) >= packet.Delay - TimeSpan.FromMilliseconds(5))
                {
                    if (downstream) Interlocked.Increment(ref _delayedDownstream);
                    else Interlocked.Increment(ref _delayedUpstream);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _worker; }
        finally { _socket.Dispose(); _stop.Dispose(); }
    }
}