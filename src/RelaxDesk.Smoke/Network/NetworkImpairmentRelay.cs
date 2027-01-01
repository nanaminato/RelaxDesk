using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;

// Test-only, loopback, opaque TLS forwarding. This models stream scheduling and
// backpressure, not IP packet loss. Each direction owns exactly one 4KiB buffer.
namespace RelaxDesk.Smoke.Network
{
    internal sealed class NetworkImpairmentRelay : IAsyncDisposable
    {
        internal sealed record Profile(int DelayMilliseconds = 0, int BytesPerSecond = 0);
        internal sealed class SharedBudget(int bytesPerSecond) : IDisposable
        {
            private readonly SemaphoreSlim _turn = new(1);
            private long _updated = Stopwatch.GetTimestamp();
            private double _available;
            private long _charged, _waitTicks;
            public long ChargedBytes => Interlocked.Read(ref _charged);
            public double WaitMs => Interlocked.Read(ref _waitTicks) * 1000d / Stopwatch.Frequency;
            public async Task Pace(int bytes, CancellationToken cancellation)
            {
                await _turn.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    // Carry a bounded credit so scheduler oversleep is not charged
                    // anew for every TCP chunk and much smaller UDP datagram.
                    double burst = Math.Max(bytes, bytesPerSecond * 0.020);
                    while (true)
                    {
                        long now = Stopwatch.GetTimestamp();
                        _available = Math.Min(burst, _available + Stopwatch.GetElapsedTime(_updated, now).TotalSeconds * bytesPerSecond);
                        _updated = now;
                        if (_available >= bytes)
                        {
                            _available -= bytes;
                            Interlocked.Add(ref _charged, bytes);
                            break;
                        }
                        long start = Stopwatch.GetTimestamp();
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling((bytes - _available) * 1000 / bytesPerSecond)), cancellation).ConfigureAwait(false);
                        Interlocked.Add(ref _waitTicks, Stopwatch.GetTimestamp() - start);
                    }
                }
                finally { _turn.Release(); }
            }
            public void Dispose() => _turn.Dispose();
        }

        internal sealed class Link(TcpClient peer, TcpClient upstream)
        {
            private Profile _profile = new();
            private SharedBudget? _sharedDownstream;
            private long _stallUntil, _bytes, _charged, _upstream;
            public long ChargedBytes => Interlocked.Read(ref _charged);
            public long UpstreamBytes => Interlocked.Read(ref _upstream);
            public long DownstreamBytes => Interlocked.Read(ref _bytes);
            public void ShareDownstream(SharedBudget? budget) => Volatile.Write(ref _sharedDownstream, budget);
            public void Configure(Profile value)
            {
                if (value.DelayMilliseconds is < 0 or > 250 || value.BytesPerSecond is < 0 or > 16 * 1024 * 1024)
                    throw new ArgumentOutOfRangeException(nameof(value));
                Volatile.Write(ref _profile, value);
            }
            public void Stall(TimeSpan duration)
            {
                if (duration < TimeSpan.Zero || duration > TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(duration));
                Interlocked.Exchange(ref _stallUntil, Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency));
            }
            private int _closed;
            public bool Closed => Volatile.Read(ref _closed) != 0;
            public void Cut()
            {
                Interlocked.Exchange(ref _closed, 1);
                peer.Close();
                upstream.Close();
            }
            public async Task Pump(Stream source, Stream destination, bool downstream, CancellationToken ct)
            {
                byte[] buffer = new byte[4096];
                while (true)
                {
                    int count = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (count == 0) return;
                    var current = Volatile.Read(ref _profile);
                    if (current.DelayMilliseconds > 0) await Task.Delay(current.DelayMilliseconds, ct).ConfigureAwait(false);
                    if (downstream)
                    {
                        double remaining = (Interlocked.Read(ref _stallUntil) - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
                        if (remaining > 0) await Task.Delay(TimeSpan.FromSeconds(remaining), ct).ConfigureAwait(false);
                        if (current.BytesPerSecond > 0) await Task.Delay(TimeSpan.FromSeconds(count / (double)current.BytesPerSecond), ct).ConfigureAwait(false);
                        if (Volatile.Read(ref _sharedDownstream) is { } shared)
                        {
                            await shared.Pace(count, ct).ConfigureAwait(false);
                            Interlocked.Add(ref _charged, count);
                        }
                    }
                    await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    if (downstream) Interlocked.Add(ref _bytes, count);
                    else Interlocked.Add(ref _upstream, count);
                }
            }
        }

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource<Link>[] _links;
        private readonly List<Task> _workers = [];
        private readonly Task _accepting;
        private readonly int _destination;
        private readonly SharedBudget? _initialDownstreamBudget;
        private static TaskCompletionSource<Link> NewLink() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public Task<Link> Connected(int index, CancellationToken ct) => _links[index].Task.WaitAsync(ct);
        public NetworkImpairmentRelay(int destination, int connections = 2, SharedBudget? initialDownstreamBudget = null)
        {
            if (connections is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(connections));
            _links = Enumerable.Range(0, connections).Select(_ => NewLink()).ToArray();
            _initialDownstreamBudget = initialDownstreamBudget;
            _destination = destination; _listener.Start(); _accepting = Accept();
        }

        private async Task Accept()
        {
            try
            {
                // Accept only the fixed control/media/file/clipboard/audio fixture attachments.
                for (int index = 0; index < _links.Length; index++)
                {
                    var peer = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    _workers.Add(Forward(peer, _links[index]));
                }
            }
            catch (Exception error) when (_stop.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task Forward(TcpClient peer, TaskCompletionSource<Link> ready)
        {
            using (peer)
            using (var upstream = new TcpClient())
            {
                Link? link = null;
                try
                {
                    peer.NoDelay = upstream.NoDelay = true;
                    peer.ReceiveBufferSize = peer.SendBufferSize = upstream.ReceiveBufferSize = upstream.SendBufferSize = 16 * 1024;
                    await upstream.ConnectAsync(IPAddress.Loopback, _destination, _stop.Token).ConfigureAwait(false);
                    link = new(peer, upstream);
                    link.ShareDownstream(_initialDownstreamBudget);
                    ready.TrySetResult(link);
                    Task incoming = link.Pump(peer.GetStream(), upstream.GetStream(), false, _stop.Token);
                    Task outgoing = link.Pump(upstream.GetStream(), peer.GetStream(), true, _stop.Token);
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
            _stop.Cancel(); _listener.Stop();
            foreach (var ready in _links) if (ready.Task.IsCompletedSuccessfully) ready.Task.Result.Cut();
            await _accepting.ConfigureAwait(false);
            await Task.WhenAll(_workers).ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
