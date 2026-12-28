using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

internal static class RelayUdpChecks
{
    private sealed class Clock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        internal void Advance(double seconds) => _now += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new IOException("UDP Relay invariant failed");
    }

    private static RelayUdpKey Key(int id) => RelayUdpKey.From(new(IPAddress.Loopback, 48201), new(IPAddress.Loopback, 20000 + id));

    internal static RelayBroker.Tunnel Open(RelayBroker broker, ECDsa key, int id, string? account = null)
    {
        var host = broker.Join(broker.Authorize($"host{id}")!)!;
        string session = broker.StartSession(host.Id, DeviceIdentity.Export(key), account ?? $"account{id}")!;
        const SessionStreamKind control = SessionStreamKind.Control;
        var tunnel = broker.StartTunnel(session, control, 1, DeviceRelayProtocol.SignViewer(key, session, control, 1), out _)!;
        Require(broker.ClaimTunnel(tunnel.Ticket, control) == tunnel);
        return tunnel;
    }

    private static byte[] Register(string ticket) => [RelayUdpProtocol.Register, .. Convert.FromHexString(ticket)];

    private static RelayUdpConfirm Prepare(RelayBroker broker, string grant, long sequence, RelayUdpKey endpoint)
    {
        var ticket = broker.Issue(grant, new(sequence, 0)).Ticket!;
        Require(broker.Issue(grant, new(sequence, 0)).Ticket == ticket);
        var packet = Register(ticket.Ticket);
        Require(broker.Route(endpoint, packet, (target, reply) => target == endpoint && reply.Length == 17 && reply[0] == 2));
        Require(broker.Route(endpoint, Register(ticket.Ticket), (_, reply) => reply.SequenceEqual(packet)));
        Require(!broker.Route(Key(999), Register(ticket.Ticket), (_, _) => true));
        return new(sequence, ticket.Ticket, Convert.ToHexString(packet.AsSpan(1)));
    }

    private static async Task Pair(RelayBroker broker, RelayBroker.MediaControl owner, int index, long sequence)
    {
        string h = owner.Host.Grant, v = owner.Viewer.Grant;
        var a = Key(index * 2);
        var b = Key(index * 2 + 1);
        var request = Prepare(broker, h, sequence, a);
        Require(await broker.Confirm(v, request, default) == 409);
        var first = broker.Confirm(h, request, default);
        Require(!first.IsCompleted && !broker.Route(a, new byte[21], (_, _) => true));
        var second = Prepare(broker, v, sequence, b);
        Require(await broker.Confirm(v, second, default) == 204 && await first == 204);
        Require(await broker.Confirm(h, request, default) == 204);
        Require(broker.Route(a, new byte[21], (target, _) => target == b));
        Require(broker.Route(b, new byte[21], (target, _) => target == a));
    }

    internal static async Task Run()
    {
        var clock = new Clock();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var defaults = RelayLimits.Read(new ConfigurationBuilder().Build());
        Require(defaults.Udp is null);
        var options = new RelayUdpOptions([IPAddress.Loopback], 48201, 48201, 20, 65536, 100, 1L << 30, 20000);
        var limits = defaults with { Udp = options };
        var broker = new RelayBroker(clock, limits);
        var owner = Open(broker, key, 0).Group.Media!;
        string h = owner.Host.Grant, v = owner.Viewer.Grant;
        var first = Prepare(broker, h, 1, Key(0));
        clock.Advance(3);
        Require(await broker.Confirm(h, first, default) == 409);
        var replacement = broker.Issue(h, new(1, 1));
        Require(replacement.Code == 200 && !broker.Route(Key(0), Register(first.Ticket), (_, _) => true));
        clock.Advance(3);
        broker.SweepMedia();
        Require(broker.MediaCounts.Tickets == 0 && broker.Issue(h, new(1, 0)).Code == 409);
        clock.Advance(10800);
        await Pair(broker, owner, 0, 2);
        foreach (int n in new[] { 0, 16, 17, 18, 20, 21, 1232, 1233, 2048 })
        {
            byte[] packet = RandomNumberGenerator.GetBytes(n);
            Require(broker.Route(Key(0), packet, (target, data) => target == Key(1) && data.SequenceEqual(packet))
                == (n is 21 or 1232));
        }
        Require(!broker.Route(Key(2), new byte[21], (_, _) => true));
        var duplicate = Open(broker, key, 1).Group.Media!;
        var conflict = broker.Issue(duplicate.Host.Grant, new(1, 0)).Ticket!;
        Require(!broker.Route(Key(0), Register(conflict.Ticket), (_, _) => true));
        Require(broker.Route(Key(0), new byte[21], (target, _) => target == Key(1)));
        for (int i = 0; i < 15; ++i) Require(broker.TrySpendVideo(owner.Group, 100, false));
        Require(!broker.Route(Key(0), new byte[21], (_, _) => true));
        clock.Advance(1);
        Require(broker.RevokeMedia(v, 2) == 204);
        await Pair(broker, duplicate, 0, 2);
        Require(broker.RevokeMedia(h, 2) == 204 && broker.Route(Key(0), new byte[21], (target, _) => target == Key(1)));
        broker.RevokeViewer("account1");
        Require(broker.Issue(duplicate.Host.Grant, new(3, 0)).Code == 401);
        var pending = Prepare(broker, h, 3, Key(1));
        var waiting = broker.Confirm(h, pending, default);
        using var cancel = new CancellationTokenSource();
        var interrupted = broker.Confirm(h, pending, cancel.Token);
        cancel.Cancel();
        try { await interrupted; throw new IOException("Expected cancellation"); }
        catch (OperationCanceledException) { }
        Require(!waiting.IsCompleted);
        clock.Advance(6);
        broker.SweepMedia();
        Require(await waiting == 409);
        broker.Revoke("host0");
        Require(broker.MediaCounts == (0, 0, 0, 0));
        Console.WriteLine("PASS registration bounds, retries, 3h renewal, WSS/UDP budget, conflict, waiter cancellation and revocation");

        foreach (int size in new[] { 1, 32, 128 })
        {
            var random = new Random(111);
            var groups = Enumerable.Range(0, size).Select(i => Open(broker, key, i).Group.Media!).ToArray();
            for (int round = 0; round <= 10; ++round)
            {
                clock.Advance(1);
                foreach (int index in Enumerable.Range(0, size).OrderBy(_ => random.Next()).Take(round == 0 ? size : (size + 1) / 2))
                {
                    if (round > 0)
                    {
                        broker.Revoke($"host{index}");
                        groups[index] = Open(broker, key, index).Group.Media!;
                    }
                    await Pair(broker, groups[index], index, 1);
                }
                Require(broker.MediaCounts == (2 * size, 0, 2 * size, size));
                for (int i = 0; i < size; i++)
                    Require(broker.Route(Key(2 * i), new byte[1232], (to, _) => to == Key(2 * i + 1)));
            }
            MeasureRouting(broker, clock, size);
            for (int i = 0; i < size; ++i) broker.Revoke($"host{i}");
            Require(broker.MediaCounts == (0, 0, 0, 0));
            Console.WriteLine($"PASS same-address broker groups={size} churn=10 residual=0");
        }
        var quota = new RelayBroker(clock, limits with { ChannelByteLimit = 65536 });
        var limited = Open(quota, key, 1).Group.Media!;
        await Pair(quota, limited, 0, 1);
        Require(quota.TrySpendVideo(limited.Group, 65494, false));
        Require(!quota.Route(Key(0), new byte[21], (_, _) => true));
        Require(quota.MediaCounts == (0, 0, 0, 0) && !quota.TrySpendVideo(limited.Group, 1, false));
        Require(RelayUdpKey.From(Key(0).Listener, new(IPAddress.Loopback.MapToIPv6(), 20000)) == Key(0));
        Require(RelayUdpKey.From(Key(0).Listener, new(IPAddress.Parse("fe80::1%2"), 20000)) !=
            RelayUdpKey.From(Key(0).Listener, new(IPAddress.Parse("fe80::1%3"), 20000)));
        Console.WriteLine("PASS exhausted quota retires Control and both paths, mapped IPv4 normalized, IPv6 scopes distinct");
        var shared = new RelayBroker(clock, limits with { Udp = options with { AccountPackets = 5, TotalPackets = 8 } });
        await Pair(shared, Open(shared, key, 0, "shared").Group.Media!, 0, 1);
        await Pair(shared, Open(shared, key, 1, "shared").Group.Media!, 1, 1);
        await Pair(shared, Open(shared, key, 2).Group.Media!, 2, 1);
        bool Transfer(int i) => shared.Route(Key(i), new byte[21], static (_, _) => true);
        Require(Transfer(0) && !Transfer(2) && Transfer(4) && !Transfer(5));
        clock.Advance(1);
        Require(Transfer(2) && Transfer(5));
        shared.RevokeViewer("shared");
        Require(!Transfer(0) && !Transfer(2) && Transfer(4));
        shared.Revoke("host2");
        Require(shared.MediaCounts == (0, 0, 0, 0));
        Console.WriteLine("PASS shared account and global packet limits, independent Viewer revocation");
        await CheckReuse(limits, key);
        await Wire(load: false);
    }

    // Isolate a single broker thread. Reuse endpoint objects and omit actual
    // socket I/O. Tick the model clock every 8 packets per pair to avoid throttling.
    private static void MeasureRouting(RelayBroker broker, Clock clock, int size)
    {
        var keys = Enumerable.Range(0, 2 * size).Select(Key).ToArray();
        var packet = new byte[1232];
        int source = 0;
        RelayBroker.SendPacket sink = (target, data) => target == keys[source ^ 1] && data.Length == packet.Length;
        void RouteBatch(int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (i % (size * 8) == 0) clock.Advance(1);
                source = i % keys.Length;
                Require(broker.Route(keys[source], packet, sink));
            }
        }
        RouteBatch(65536);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        const int count = 1048576;
        long start = Stopwatch.GetTimestamp();
        RouteBatch(count);
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        Console.WriteLine($"BROKER_ONLY pairs={size} pps={count / seconds:F0} elapsed_ms={seconds * 1000:F1} process_cpu_ms={cpuMs:F1} thread_alloc_B={allocated} working_set_B={process.WorkingSet64}");
    }

    // One released endpoint, no background traffic. Cooldown is an experimental
    // admission gate only. Exercise the real broker on both sides of that gate.
    private static async Task CheckReuse(RelayLimits limits, ECDsa key)
    {
        foreach (int hold in new[] { 0, 5, 30 })
        {
            int conflicts = 0, forwarded = 0, longest = 0;
            foreach (int delay in new[] { 0, 1, 6, 31 })
            {
                var clock = new Clock();
                var broker = new RelayBroker(clock, limits);
                var a = Open(broker, key, 0).Group.Media!;
                var b = Open(broker, key, 1).Group.Media!;
                await Pair(broker, a, 0, 1);
                byte[] late = RandomNumberGenerator.GetBytes(100);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                var sending = Task.Run(() => broker.Route(Key(0), late, (target, _) =>
                {
                    entered.SetResult();
                    return release.Wait(TimeSpan.FromSeconds(5)) && target == Key(1);
                }));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var cleanup = Task.Run(() =>
                {
                    started.SetResult();
                    return broker.RevokeMedia(a.Host.Grant, 1);
                });
                await started.Task;
                Require(!cleanup.IsCompleted);
                release.Set();
                Require(await sending && await cleanup == 204);
                clock.Advance(delay);
                Require(!broker.Route(Key(0), late, (_, _) => true));
                if (delay < hold)
                {
                    conflicts++;
                    longest = Math.Max(longest, hold - delay);
                    clock.Advance(hold - delay);
                }
                var host = Prepare(broker, b.Host.Grant, 1, Key(0));
                var viewer = Prepare(broker, b.Viewer.Grant, 1, Key(3));
                var first = broker.Confirm(b.Host.Grant, host, default);
                Require(await broker.Confirm(b.Viewer.Grant, viewer, default) == 204 && await first == 204);
                Require(broker.RevokeMedia(a.Viewer.Grant, 1) == 204);
                long previous = a.Bytes;
                Require(broker.Route(Key(0), late, (target, bytes) => target == Key(3) && bytes.SequenceEqual(late)));
                Require(a.Bytes == previous && b.Bytes == late.Length);
                forwarded += late.Length;
                broker.Revoke("host0");
                broker.Revoke("host1");
                Require(broker.MediaCounts == (0, 0, 0, 0));
            }
            Require(conflicts == (hold == 0 ? 0 : hold == 5 ? 2 : 3) && longest == hold);
            Console.WriteLine($"PASS modeled hold_s={hold} conflicts={conflicts}/4 max_wait_s={longest} late_after_rebind_bytes={forwarded} billed=new");
        }
    }

    private sealed class LoseReply(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal int Tickets, Confirms;
        internal Action? AfterConfirm;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (response.IsSuccessStatusCode && request.RequestUri!.AbsolutePath == RelayUdpProtocol.ConfirmPath)
                AfterConfirm?.Invoke();
            if (response.IsSuccessStatusCode && request.RequestUri!.AbsolutePath switch
            {
                RelayUdpProtocol.TicketPath => ++Tickets == 1,
                RelayUdpProtocol.ConfirmPath => ++Confirms == 1,
                _ => false
            })
            {
                response.Dispose();
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "Injected lost Relay reply");
            }
            return response;
        }
    }

    internal static async Task Wire(bool load)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(load ? 120 : 20));
        var ct = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("relaxdesk-udp-");
        try
        {
            int port;
            using (var reserve = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                port = ((IPEndPoint)reserve.Client.LocalEndPoint!).Port;
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            var path = Path.Combine(folder.FullName, "test.pfx");
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, password));
            await using var app = DirectoryServer.Create(["--urls", "https://127.0.0.1:0",
                "--Kestrel:Certificates:Default:Path", path, "--Kestrel:Certificates:Default:Password", password,
                "--Directory:Database", Path.Combine(folder.FullName, "test.db"), "--Logging:LogLevel:Default", "Warning",
                "--Relay:Udp:Enabled", "true", "--Relay:Udp:Listen", "127.0.0.1", "--Relay:Udp:Port", port.ToString(),
                "--Relay:Udp:AdvertisedPort", port.ToString()]);
            await app.StartAsync(ct);
            var broker = app.Services.GetRequiredService<RelayBroker>();
            var origin = new Uri(app.Urls.Single());
            using var http = new HttpMessageInvoker(DeviceDirectoryTls.Handler(false, cert.GetCertHashString(HashAlgorithmName.SHA256), null));
            if (load)
            {
                try { await RelaySocketLoad.Run(broker, origin, http, ct); }
                finally { await app.StopAsync(CancellationToken.None); }
                return;
            }
            using var viewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var host = broker.Join(broker.Authorize("loopback")!)!;
            var token = broker.StartSession(host.Id, DeviceIdentity.Export(viewer))!;
            const SessionStreamKind control = SessionStreamKind.Control;
            var opening = DeviceRelayProtocol.Open(origin, DeviceRelayProtocol.ViewerPath, token, ct, control, http, viewer, 1);
            var offer = await host.Offers.Reader.ReadAsync(ct);
            using var hostSocket = await DeviceRelayProtocol.Open(origin, DeviceRelayProtocol.HostStreamPath, offer.Ticket, ct, control, http);
            using var viewerSocket = await opening;
            var h = DeviceRelayProtocol.ReadMediaGrant(hostSocket, origin, http)!;
            var loss = new LoseReply(DeviceDirectoryTls.Handler(false, cert.GetCertHashString(HashAlgorithmName.SHA256), null));
            using var unreliable = new HttpMessageInvoker(loss);
            var v = DeviceRelayProtocol.ReadMediaGrant(viewerSocket, origin, unreliable)!;
            Require(h.Credential != v.Credential);
            using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var proxies = await Task.WhenAll(h.Register(1, ((IPEndPoint)listener.Client.LocalEndPoint!).Port, ct), v.Register(1, 0, ct));
            await using (proxies[0])
            await using (proxies[1])
            {
                Require(loss.Tickets == 2 && loss.Confirms == 2 && broker.MediaCounts == (2, 0, 2, 1));
                Console.WriteLine("PASS lost ticket and confirmation replies, one active pair");
                byte[] bytes = RandomNumberGenerator.GetBytes(1232);
                await client.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, proxies[1].Port), ct);
                var incoming = await listener.ReceiveAsync(ct);
                Require(incoming.Buffer.SequenceEqual(bytes));
                await listener.SendAsync(bytes, incoming.RemoteEndPoint, ct);
                Require((await client.ReceiveAsync(ct)).Buffer.SequenceEqual(bytes));
            }
            Require(broker.MediaCounts == (2, 0, 0, 1));
            // Invalidate the source after the server has committed the pair but
            // before Register sees its successful HTTPS response.
            int invalidated = 0;
            loss.AfterConfirm = () => v.RecheckRoute((source, target) =>
            {
                Require(source.Equals(IPAddress.Loopback) && target.Port == port);
                ++invalidated;
                return false;
            });
            var hostProxy = h.Register(2, ((IPEndPoint)listener.Client.LocalEndPoint!).Port, ct);
            try
            {
                await using var unexpected = await v.Register(2, 0, ct);
                throw new IOException("Late confirmation published a proxy for a lost route");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && invalidated == 1) { }
            finally
            {
                loss.AfterConfirm = null;
                await (await hostProxy).DisposeAsync();
            }
            Require(broker.MediaCounts == (2, 0, 0, 1));
            Console.WriteLine("PASS invalidated source rejects late HTTPS confirmation and retires both bindings");
            var active = await Task.WhenAll(h.Register(3, ((IPEndPoint)listener.Client.LocalEndPoint!).Port, ct),
                v.Register(3, 0, ct));
            await using (active[0])
            await using (active[1])
            {
                Require(broker.MediaCounts == (2, 0, 2, 1));
                proxies[1].Route.Recheck((_, _) => false);
                v.RecheckRoute();
                Require(!active[1].Route.Lost.IsCancellationRequested && !active[1].Completion.IsCompleted);
                v.RecheckRoute((_, _) => false);
                await active[1].Completion.WaitAsync(TimeSpan.FromSeconds(2), ct);
                Require(active[1].Route.Lost.IsCancellationRequested && !active[0].Completion.IsCompleted);
                Console.WriteLine("PASS late route callback isolated and active lost route stops only its own proxy");
                hostSocket.Abort();
                while (broker.MediaCounts != (0, 0, 0, 0)) await Task.Delay(10, ct);
                Require(broker.Issue(v.Credential, new(4, 0)).Code == 401);
                Console.WriteLine("PASS Host Control abort retires active pair before proxy disposal");
            }
            broker.Leave(host);
            viewerSocket.Abort();
            await app.StopAsync(ct);
            Console.WriteLine("PASS real WSS role grants, same-origin HTTPS, UDP registration, two proxies, bidirectional 1232 bytes");
        }
        finally { folder.Delete(recursive: true); }
    }
}
