using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

// Test-only, loopback, opaque TLS forwarding. This models stream scheduling and
// backpressure, not IP packet loss. Each direction owns exactly one 4KiB buffer.
internal sealed class NetworkImpairmentRelay : IAsyncDisposable
{
    internal sealed record Profile(int DelayMilliseconds = 0, int BytesPerSecond = 0);
    internal sealed class SharedBudget(int bytesPerSecond) : IDisposable
    {
        readonly SemaphoreSlim turn = new(1);
        long updated = Stopwatch.GetTimestamp();
        double available;
        public async Task Pace(int bytes, CancellationToken cancellation)
        {
            await turn.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                // Carry a bounded credit so scheduler oversleep is not charged
                // anew for every TCP chunk and much smaller UDP datagram.
                double burst = Math.Max(bytes, bytesPerSecond * 0.020);
                while (true)
                {
                    long now = Stopwatch.GetTimestamp();
                    available = Math.Min(burst, available + Stopwatch.GetElapsedTime(updated, now).TotalSeconds * bytesPerSecond);
                    updated = now;
                    if (available >= bytes)
                    {
                        available -= bytes;
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling((bytes - available) * 1000 / bytesPerSecond)), cancellation).ConfigureAwait(false);
                }
            }
            finally { turn.Release(); }
        }
        public void Dispose() => turn.Dispose();
    }

    internal sealed class Link(TcpClient peer, TcpClient upstream)
    {
        Profile profile = new();
        SharedBudget? sharedDownstream;
        long stallUntil, bytes;
        public long DownstreamBytes => Interlocked.Read(ref bytes);
        public void ShareDownstream(SharedBudget? budget) => Volatile.Write(ref sharedDownstream, budget);
        public void Configure(Profile value)
        {
            if (value.DelayMilliseconds is < 0 or > 250 || value.BytesPerSecond is < 0 or > 16 * 1024 * 1024)
                throw new ArgumentOutOfRangeException(nameof(value));
            Volatile.Write(ref profile, value);
        }
        public void Stall(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero || duration > TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(duration));
            Interlocked.Exchange(ref stallUntil, Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency));
        }
        public void Cut() { peer.Close(); upstream.Close(); }
        public async Task Pump(Stream source, Stream destination, bool downstream, CancellationToken ct)
        {
            byte[] buffer = new byte[4096];
            while (true)
            {
                int count = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (count == 0) return;
                var current = Volatile.Read(ref profile);
                if (current.DelayMilliseconds > 0) await Task.Delay(current.DelayMilliseconds, ct).ConfigureAwait(false);
                if (downstream)
                {
                    double remaining = (Interlocked.Read(ref stallUntil) - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
                    if (remaining > 0) await Task.Delay(TimeSpan.FromSeconds(remaining), ct).ConfigureAwait(false);
                    if (current.BytesPerSecond > 0) await Task.Delay(TimeSpan.FromSeconds(count / (double)current.BytesPerSecond), ct).ConfigureAwait(false);
                    if (Volatile.Read(ref sharedDownstream) is { } shared) await shared.Pace(count, ct).ConfigureAwait(false);
                }
                await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                if (downstream) Interlocked.Add(ref bytes, count);
            }
        }
    }

    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource<Link>[] links;
    readonly List<Task> workers = [];
    readonly Task accepting;
    readonly int destination;
    readonly SharedBudget? initialDownstreamBudget;
    static TaskCompletionSource<Link> NewLink() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public Task<Link> Connected(int index, CancellationToken ct) => links[index].Task.WaitAsync(ct);
    public NetworkImpairmentRelay(int destination, int connections = 2, SharedBudget? initialDownstreamBudget = null)
    {
        if (connections is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(connections));
        links = Enumerable.Range(0, connections).Select(_ => NewLink()).ToArray();
        this.initialDownstreamBudget = initialDownstreamBudget;
        this.destination = destination; listener.Start(); accepting = Accept();
    }
    async Task Accept()
    {
        try
        {
            // Accept only the fixed control/media/file/clipboard/audio fixture attachments.
            for (int index = 0; index < links.Length; index++)
            {
                var peer = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                workers.Add(Forward(peer, links[index]));
            }
        }
        catch (Exception error) when (stop.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    async Task Forward(TcpClient peer, TaskCompletionSource<Link> ready)
    {
        using (peer)
        using (var upstream = new TcpClient())
        {
            Link? link = null;
            try
            {
                peer.NoDelay = upstream.NoDelay = true;
                peer.ReceiveBufferSize = peer.SendBufferSize = upstream.ReceiveBufferSize = upstream.SendBufferSize = 16 * 1024;
                await upstream.ConnectAsync(IPAddress.Loopback, destination, stop.Token).ConfigureAwait(false);
                link = new(peer, upstream);
                link.ShareDownstream(initialDownstreamBudget);
                ready.TrySetResult(link);
                Task incoming = link.Pump(peer.GetStream(), upstream.GetStream(), false, stop.Token);
                Task outgoing = link.Pump(upstream.GetStream(), peer.GetStream(), true, stop.Token);
                await Task.WhenAny(incoming, outgoing).ConfigureAwait(false);
                link.Cut();
                try { await Task.WhenAll(incoming, outgoing).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            { ready.TrySetException(e); }
            finally { link?.Cut(); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel(); listener.Stop();
        foreach (var ready in links) if (ready.Task.IsCompletedSuccessfully) ready.Task.Result.Cut();
        await accepting.ConfigureAwait(false);
        await Task.WhenAll(workers).ConfigureAwait(false);
        stop.Dispose();
    }
}
