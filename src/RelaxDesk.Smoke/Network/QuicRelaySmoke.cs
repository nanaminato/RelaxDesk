using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Smoke.Network;

// P0.2. No public listener or registration service. Preassign only the ephemeral sockets
// created by this process. Observe UDP datagrams outside both loopback proxies.
internal static class QuicRelaySmoke
{
    public static async Task Run(string native)
    {
        string path = Path.GetFullPath(native);
        NativeLibrary.SetDllImportResolver(typeof(WindowsQuicDatagrams).Assembly,
            (name, _, _) => name == "RelaxDesk.Native.dll" ? NativeLibrary.Load(path) : 0);
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            await Exercise(address, false);
            await Exercise(address, true);
        }
    }

    private static UdpClient Bind(IPAddress address)
    {
        var udp = new UdpClient(new IPEndPoint(address, 0));
        udp.Client.ReceiveBufferSize = 1 << 20;
        if (address.AddressFamily == AddressFamily.InterNetwork) udp.DontFragment = true;
        return udp;
    }

    private static IPEndPoint Local(UdpClient udp) => (IPEndPoint)udp.Client.LocalEndPoint!;

    private sealed class Leg(IPEndPoint relay, int listener = 0) : IDisposable
    {
        private readonly UdpClient _local = Bind(IPAddress.Loopback);
        private readonly UdpClient _external = Bind(relay.Address);
        private IPEndPoint? _peer = listener > 0 ? new(IPAddress.Loopback, listener) : null;
        private readonly ConcurrentQueue<byte[]> _sent = new();
        internal readonly ConcurrentQueue<byte[]> Expected = new();
        internal int Port => Local(_local).Port;
        internal IPEndPoint Address => Local(_external);
        internal int First, Maximum, Count, Delivered;

        public void Dispose() { _local.Dispose(); _external.Dispose(); }

        internal void Check(byte[] actual)
        {
            if (!_sent.TryDequeue(out var original) || !original.AsSpan().SequenceEqual(actual))
                throw new IOException("Outbound datagram changed or reordered");
            if (++Count == 1) First = actual.Length;
            Maximum = Math.Max(Maximum, actual.Length);
        }

        internal Task Pump(CancellationToken ct)
        {
            _external.Connect(relay);
            return Task.WhenAll(Outbound(), Inbound());

            async Task Outbound()
            {
                while (true)
                {
                    var packet = await _local.ReceiveAsync(ct);
                    if (!IPAddress.IsLoopback(packet.RemoteEndPoint.Address)) continue;
                    _peer ??= packet.RemoteEndPoint;
                    if (!_peer.Equals(packet.RemoteEndPoint)) continue;
                    _sent.Enqueue(packet.Buffer);
                    await _external.SendAsync(packet.Buffer, ct);
                }
            }

            async Task Inbound()
            {
                while (true)
                {
                    var packet = await _external.ReceiveAsync(ct);
                    if (!Expected.TryDequeue(out var expected) || !expected.AsSpan().SequenceEqual(packet.Buffer))
                        throw new IOException("Inbound datagram changed, crossed sessions or reordered");
                    await _local.SendAsync(packet.Buffer, _peer!, ct);
                    Delivered++;
                }
            }
        }
    }

    private static async Task Exercise(IPAddress address, bool blackhole)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var relay = Bind(address);
        using var certificate = SessionCertificate.Create();
        using var host = WindowsQuicDatagrams.ListenRelay(certificate);
        using var other = WindowsQuicDatagrams.ListenRelay(certificate);
        using var a = new Leg(Local(relay), host.Port);
        using var b = new Leg(Local(relay));
        using var c = new Leg(Local(relay), other.Port);
        using var d = new Leg(Local(relay));
        var routes = new Dictionary<IPEndPoint, (Leg Source, Leg Target)>
        {
            [a.Address] = (a, b), [b.Address] = (b, a), [c.Address] = (c, d), [d.Address] = (d, c)
        };
        if (routes.Count != 4) throw new IOException("Duplicate outer socket");
        int dropped = 0;
        using var viewerA = WindowsQuicDatagrams.ConnectRelay(b.Port, certificate);
        using var viewerB = WindowsQuicDatagrams.ConnectRelay(d.Port, certificate);
        var tasks = new[] { Forward(), a.Pump(ct), b.Pump(ct), c.Pump(ct), d.Pump(ct) };
        try
        {
            await Task.WhenAll(Transfer(host, viewerA, 1, blackhole), Transfer(other, viewerB, 2, false));
            if (blackhole != (dropped > 0)) throw new IOException("Wrong impairment");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) when (tasks.All(t => !t.IsFaulted)) { }
            Console.WriteLine($"family={address.AddressFamily} asymmetric={blackhole} dropped={dropped} " +
                string.Join(" ", new[] { a, b, c, d }.Select(l => $"first/max/tx/rx={l.First}/{l.Maximum}/{l.Count}/{l.Delivered}")));
        }
        foreach (var leg in new[] { a, b, c, d })
            if (leg.First < 1200 || leg.Maximum > 1232 || (leg.Delivered == 0) != (blackhole && leg == b))
                throw new IOException("QUIC Initial or path MTU outside the relay bound");

        async Task Forward()
        {
            while (true)
            {
                var packet = await relay.ReceiveAsync(ct);
                if (!routes.TryGetValue(packet.RemoteEndPoint, out var route)) continue;
                route.Source.Check(packet.Buffer);
                if (blackhole && route.Source == a && packet.Buffer.Length > 256)
                {
                    dropped++;
                    continue;
                }
                route.Target.Expected.Enqueue(packet.Buffer);
                await relay.SendAsync(packet.Buffer, route.Target.Address, ct);
            }
        }

        async Task Transfer(WindowsQuicDatagrams server, WindowsQuicDatagrams viewer, int marker, bool impaired)
        {
            using var stage = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stage.CancelAfter(QuicDatagramAttachment.ProbeLimit);
            var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(20));
            var value = ticket.Value;
            int[] budgets;
            try
            {
                budgets = await Task.WhenAll(QuicDatagramAttachment.Accept(server, ticket, stage.Token),
                    QuicDatagramAttachment.Connect(viewer, value, stage.Token));
            }
            catch (OperationCanceledException) when (impaired && !ct.IsCancellationRequested) { return; }
            if (impaired || budgets[0] != budgets[1]) throw new IOException("Unexpected QUIC attachment");
            int budget = budgets[0];
            var writer = new DatagramVideoChannel(budget, server.SendAsync, server.ReceiveAsync);
            var reader = new DatagramVideoChannel(budget, viewer.SendAsync, viewer.ReceiveAsync);
            var payload = new byte[65536];
            var random = new Random(marker);
            for (int i = 1; i <= 24; i++)
            {
                random.NextBytes(payload);
                var receive = reader.Read(ct);
                await writer.Write(new(MediaCodec.H264, i, i * 1_000_000L, 1280, 720, true, false, 0, 0, [], payload), ct);
                var frame = await receive;
                if (frame.Sequence != i || !frame.Data.SequenceEqual(payload))
                    throw new IOException("Unexpected application payload");
                await Task.Delay(10, ct);
            }
            Console.WriteLine($"PASS session={marker} frames=24 bytes_per_frame=65536 budget={budget}");
        }
    }
}
