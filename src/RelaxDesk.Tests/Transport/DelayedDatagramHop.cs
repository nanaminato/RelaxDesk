using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

// Test-only propagation delay on a nominated loopback path. Each direction has
// a separate bounded queue so delay does not serialize the packet send rate.
internal sealed class DelayedDatagramHop : IAsyncDisposable
{
    readonly record struct Delivery(byte[] Data, IPEndPoint Destination, long ReceivedAt, TimeSpan Delay);

    readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    readonly CancellationTokenSource stop = new();
    readonly Task worker;
    int delayMilliseconds;
    int delayedDownstream, delayedUpstream, dropped;
    int downstreamLossInterval, injectedDownstreamDrops;

    public DelayedDatagramHop(IPEndPoint host) => worker = Forward(host);
    public IPEndPoint Endpoint => (IPEndPoint)socket.Client.LocalEndPoint!;
    public void SetDelay(int milliseconds) => Volatile.Write(ref delayMilliseconds, milliseconds);
    public void SetDownstreamLossInterval(int interval) => Volatile.Write(ref downstreamLossInterval, interval);
    public int DelayedDownstream => Volatile.Read(ref delayedDownstream);
    public int DelayedUpstream => Volatile.Read(ref delayedUpstream);
    public int Dropped => Volatile.Read(ref dropped);
    public int InjectedDownstreamDrops => Volatile.Read(ref injectedDownstreamDrops);

    async Task Forward(IPEndPoint host)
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
                try { packet = await socket.ReceiveAsync(stop.Token); }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionReset) { continue; }
                long now = Stopwatch.GetTimestamp();
                var delay = TimeSpan.FromMilliseconds(Volatile.Read(ref delayMilliseconds));
                if (packet.RemoteEndPoint.Equals(host))
                {
                    int lossInterval = Volatile.Read(ref downstreamLossInterval);
                    if (lossInterval > 0 && ++downstreamSinceDrop == lossInterval)
                    {
                        downstreamSinceDrop = 0;
                        Interlocked.Increment(ref injectedDownstreamDrops);
                        continue;
                    }
                    if (viewer is not null && !incoming.Writer.TryWrite(new(packet.Buffer, viewer, now, delay)))
                        Interlocked.Increment(ref dropped);
                }
                else
                {
                    viewer ??= packet.RemoteEndPoint;
                    if (packet.RemoteEndPoint.Equals(viewer) && !outgoing.Writer.TryWrite(new(packet.Buffer, host, now, delay)))
                        Interlocked.Increment(ref dropped);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            incoming.Writer.TryComplete();
            outgoing.Writer.TryComplete();
            await Task.WhenAll(down, up);
        }
    }

    static Channel<Delivery> NewQueue() => Channel.CreateBounded<Delivery>(new BoundedChannelOptions(512)
    {
        SingleReader = true, SingleWriter = true
    });

    async Task Deliver(ChannelReader<Delivery> reader, bool downstream)
    {
        try
        {
            await foreach (var packet in reader.ReadAllAsync(stop.Token))
            {
                var remaining = packet.Delay - Stopwatch.GetElapsedTime(packet.ReceivedAt);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, stop.Token);
                await socket.SendAsync(packet.Data.AsMemory(), packet.Destination, stop.Token);
                if (packet.Delay > TimeSpan.Zero && Stopwatch.GetElapsedTime(packet.ReceivedAt) >= packet.Delay - TimeSpan.FromMilliseconds(5))
                {
                    if (downstream) Interlocked.Increment(ref delayedDownstream);
                    else Interlocked.Increment(ref delayedUpstream);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await worker; }
        finally { socket.Dispose(); stop.Dispose(); }
    }
}
