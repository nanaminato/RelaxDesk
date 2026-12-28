using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

internal static class RelaySocketLoad
{
    private const int Repeats = 16;
    private sealed record Pair(RelayMediaGrant Host, RelayMediaGrant Viewer);
    private sealed record Link(UdpClient Listener, UdpClient Client, IPEndPoint Destination);

    internal static async Task Run(RelayBroker broker, Uri origin, HttpMessageInvoker http, CancellationToken ct)
    {
        // Keep all controls and proxies live at once, but bound simultaneous sends.
        var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct };
        using var process = Process.GetCurrentProcess();
        foreach (int count in new[] { 1, 32, 128 })
        {
            var hosts = new ConcurrentBag<RelayBroker.Host>();
            var controls = new ConcurrentBag<ClientWebSocket>();
            using var readers = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pumps = new ConcurrentBag<Task>();
            var pairs = new ConcurrentBag<Pair>();
            try
            {
                await Pace(Enumerable.Range(0, count), 2, options, async (id, token) =>
                {
                    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    var host = broker.Join(broker.Authorize($"load{id}")!)!;
                    hosts.Add(host);
                    var session = broker.StartSession(host.Id, DeviceIdentity.Export(key))!;
                    const SessionStreamKind control = SessionStreamKind.Control;
                    var opening = DeviceRelayProtocol.Open(origin, DeviceRelayProtocol.ViewerPath, session, token, control, http, key, 1);
                    var offer = await host.Offers.Reader.ReadAsync(token);
                    var h = await DeviceRelayProtocol.Open(origin, DeviceRelayProtocol.HostStreamPath, offer.Ticket, token, control, http);
                    controls.Add(h);
                    var v = await opening;
                    controls.Add(v);
                    pumps.Add(ReadControl(h, readers.Token));
                    pumps.Add(ReadControl(v, readers.Token));
                    pairs.Add(new(DeviceRelayProtocol.ReadMediaGrant(h, origin, http)!,
                        DeviceRelayProtocol.ReadMediaGrant(v, origin, http)!));
                });
                for (int round = 1; round <= 2; ++round)
                {
                    var proxies = new ConcurrentBag<RelayUdpProxy>();
                    var links = new ConcurrentBag<Link>();
                    var sockets = new ConcurrentBag<UdpClient>();
                    try
                    {
                        async Task<RelayUdpProxy> Register(RelayMediaGrant grant, int port, CancellationToken token)
                        {
                            var proxy = await grant.Register(round, port, token);
                            proxies.Add(proxy);
                            return proxy;
                        }
                        await Pace(pairs, 4, options, async (pair, token) =>
                        {
                            var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                            sockets.Add(listener);
                            var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                            sockets.Add(client);
                            var endpoints = await Task.WhenAll(
                                Register(pair.Host, ((IPEndPoint)listener.Client.LocalEndPoint!).Port, token),
                                Register(pair.Viewer, 0, token));
                            links.Add(new(listener, client, new(IPAddress.Loopback, endpoints[1].Port)));
                        });
                        if (broker.MediaCounts != (2 * count, 0, 2 * count, count) || links.Count != count)
                            throw new IOException("Missing active relay pairs");
                        var before = process.TotalProcessorTime;
                        var timer = Stopwatch.StartNew();
                        await Parallel.ForEachAsync(links, options, Echo);
                        timer.Stop();
                        process.Refresh();
                        var cpu = (process.TotalProcessorTime - before).TotalMilliseconds;
                        int packets = 2 * count * Repeats;
                        Console.WriteLine($"UDP sockets pairs={count} round={round} packets={packets} elapsed_ms={timer.Elapsed.TotalMilliseconds:F1} cpu_ms={cpu:F1} working_set={process.WorkingSet64}");
                    }
                    finally
                    {
                        foreach (var socket in sockets) socket.Dispose();
                        await Pace(proxies, 1, new ParallelOptions { MaxDegreeOfParallelism = 8 }, (p, _) => p.DisposeAsync());
                    }
                    if (proxies.Any(p => !p.Completion.IsCompletedSuccessfully) || broker.MediaCounts != (2 * count, 0, 0, count))
                        throw new IOException("Proxy worker or UDP binding survived disposal");
                    if (pumps.Any(task => task.IsCompleted)) throw new IOException("Lost Control while reusing grants");
                }
            }
            finally
            {
                await readers.CancelAsync();
                foreach (var control in controls) control.Dispose();
                foreach (var host in hosts) broker.Leave(host);
                await Task.WhenAll(pumps);
            }
            if (broker.MediaCounts != (0, 0, 0, 0)) throw new IOException("Media state survived disconnect");
            Console.WriteLine($"PASS active WSS pairs={count} registrations=2 residual=0");
        }
    }

    // ClientWebSocket processes keepalive replies only during an outstanding read.
    private static async Task ReadControl(ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            await socket.ReceiveAsync(new byte[1].AsMemory(), ct);
            if (!ct.IsCancellationRequested) throw new IOException("Unexpected Control data or closure");
        }
        catch (Exception error) when (ct.IsCancellationRequested &&
            error is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
    }

    // DirectoryServer allows 64 HTTP requests/s per source bucket. All clients
    // here share loopback. Leave headroom and keep rate limiting enabled.
    private static async Task Pace<T>(IEnumerable<T> items, int requests, ParallelOptions options,
        Func<T, CancellationToken, ValueTask> operation)
    {
        foreach (var batch in items.Chunk(56 / requests))
        {
            await Parallel.ForEachAsync(batch, options, operation);
            await Task.Delay(1100, options.CancellationToken);
        }
    }

    private static async ValueTask Echo(Link link, CancellationToken ct)
    {
        var bytes = RandomNumberGenerator.GetBytes(1232);
        for (byte i = 0; i < Repeats; ++i)
        {
            bytes[0] = i;
            await link.Client.SendAsync(bytes, link.Destination, ct);
            var packet = await link.Listener.ReceiveAsync(ct);
            if (!packet.Buffer.AsSpan().SequenceEqual(bytes)) throw new IOException("Wrong host payload");
            await link.Listener.SendAsync(packet.Buffer, packet.RemoteEndPoint, ct);
            if (!(await link.Client.ReceiveAsync(ct)).Buffer.AsSpan().SequenceEqual(bytes))
                throw new IOException("Wrong viewer payload");
        }
    }
}
