using System.Net;
using System.Net.Sockets;

// A pair of outbound connections to the isolated N90 worker. Only the initial
// registration goes around netem. Every application byte traverses the kernel hop.
internal static class NetLabHop
{
    static int next;
    public static bool Enabled => Environment.GetEnvironmentVariable("RD_LAB_ENDPOINT") != null;
    static IPEndPoint Gateway => IPEndPoint.Parse(Environment.GetEnvironmentVariable("RD_LAB_ENDPOINT")!);
    static byte[] Header(int channel, int side) =>
        [.. Convert.FromHexString(Environment.GetEnvironmentVariable("RD_LAB_TOKEN")!), checked((byte)channel), (byte)side];

    public static async Task<(TcpClient, TcpClient)> Pair(CancellationToken ct)
    {
        int channel = Interlocked.Increment(ref next);
        async Task<TcpClient> Connect(int side)
        {
            var socket = new TcpClient { NoDelay = true };
            try
            {
                await socket.ConnectAsync(Gateway, ct);
                var stream = socket.GetStream();
                await stream.WriteAsync(Header(channel, side), ct);
                var ack = new byte[1];
                await stream.ReadExactlyAsync(ack, ct);
                if (ack[0] != 'K') throw new IOException("Gateway refused TCP");
                return socket;
            }
            catch { socket.Dispose(); throw; }
        }
        var left = await Connect(0);
        try { return (left, await Connect(1)); }
        catch { left.Dispose(); throw; }
    }

    public static async ValueTask<Stream> ViaGateway(IPEndPoint endpoint, CancellationToken ct, CancellationToken opening = default)
    {
        if (!IPAddress.IsLoopback(endpoint.Address)) throw new ArgumentException("Expected local fixture");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, opening);
        var (left, right) = await Pair(linked.Token);
        var backend = new TcpClient { NoDelay = true };
        try
        {
            await backend.ConnectAsync(endpoint, linked.Token);
            _ = Bridge(right, backend, ct);
            return left.GetStream();
        }
        catch { left.Dispose(); right.Dispose(); backend.Dispose(); throw; }
    }

    static async Task Bridge(TcpClient right, TcpClient backend, CancellationToken ct)
    {
        using (right)
        using (backend)
        {
            var a = right.GetStream();
            var b = backend.GetStream();
            await Forward(a, b, ct);
        }
    }

    static async Task Forward(Stream a, Stream b, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var up = a.CopyToAsync(b, stop.Token);
            var down = b.CopyToAsync(a, stop.Token);
            await Task.WhenAny(up, down);
            await stop.CancelAsync();
            await Task.WhenAll(up, down);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    public static async Task Proxy(TcpListener listener, IPEndPoint endpoint, CancellationToken ct)
    {
        async Task Serve(TcpClient client)
        {
            using (client)
            {
                client.NoDelay = true;
                using var remote = await ViaGateway(endpoint, ct);
                await Forward(client.GetStream(), remote, ct);
            }
        }
        while (!ct.IsCancellationRequested)
            _ = Serve(await listener.AcceptTcpClientAsync(ct));
    }

    public sealed class Udp : IDisposable
    {
        readonly UdpClient front;
        readonly UdpClient back = new(new IPEndPoint(IPAddress.Loopback, 0));
        readonly UdpClient left = new();
        readonly UdpClient right = new();
        private long sent, received;
        public long Sent => Interlocked.Read(ref sent);
        public long Received => Interlocked.Read(ref received);
        public IPEndPoint Endpoint => (IPEndPoint)front.Client.LocalEndPoint!;
        public Udp(IPEndPoint host, int localPort = 0)
        {
            try
            {
                front = new(new IPEndPoint(IPAddress.Loopback, localPort));
                int channel = Interlocked.Increment(ref next);
                foreach (var socket in new[] { left, right, front, back })
                    socket.Client.ReceiveBufferSize = 256 * 1024;
                Register(left, Header(channel, 0));
                Register(right, Header(channel, 1));
                back.Connect(host);
                _ = Pump(front, left, true);
                _ = Pump(left, front);
                _ = Pump(right, back);
                _ = Pump(back, right);
            }
            catch { Dispose(); throw; }
        }

        static void Register(UdpClient socket, byte[] header)
        {
            socket.Connect(Gateway);
            socket.Client.ReceiveTimeout = 3000;
            socket.Send(header);
            IPEndPoint? source = null;
            if (socket.Receive(ref source) is not [(byte)'K']) throw new IOException("Gateway refused UDP");
        }

        async Task Pump(UdpClient source, UdpClient target, bool learn = false)
        {
            try
            {
                while (true)
                {
                    var datagram = await source.ReceiveAsync();
                    if (learn)
                    {
                        source.Connect(datagram.RemoteEndPoint);
                        learn = false;
                    }
                    await target.SendAsync(datagram.Buffer);
                    if (source == right) Interlocked.Add(ref sent, datagram.Buffer.Length);
                    if (source == left) Interlocked.Add(ref received, datagram.Buffer.Length);
                }
            }
            catch (ObjectDisposedException) { }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.OperationAborted or SocketError.ConnectionReset) { }
        }

        public void Dispose()
        {
            front?.Dispose();
            back.Dispose();
            left.Dispose();
            right.Dispose();
        }
    }
}
