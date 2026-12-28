using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

// ADB reverse transports TCP only. Preserve one UDP payload per test WebSocket
// message between the two loopback networks. Never used in product builds.
internal static class UsbDatagramHop
{
    internal static async Task Run(WebSocket ws, int port, bool onDevice, CancellationToken cancellation)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, onDevice ? port : 0));
        IPEndPoint? peer = onDevice ? null : new(IPAddress.Loopback, port);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var ct = stop.Token;
        var up = ToWire();
        var down = FromWire();
        var first = await Task.WhenAny(up, down);
        await stop.CancelAsync();
        try { await Task.WhenAll(up, down); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException && !first.IsFaulted) { }
        await first;

        async Task ToWire()
        {
            while (true)
            {
                var msg = await udp.ReceiveAsync(ct);
                if (msg.Buffer.Length > RelayUdpProtocol.MaximumData ||
                    !IPAddress.IsLoopback(msg.RemoteEndPoint.Address)) continue;
                var source = Interlocked.CompareExchange(ref peer, msg.RemoteEndPoint, null);
                if (source is not null && !source.Equals(msg.RemoteEndPoint)) continue;
                await ws.SendAsync(msg.Buffer.AsMemory(), WebSocketMessageType.Binary, true, ct);
            }
        }

        async Task FromWire()
        {
            var data = new byte[RelayUdpProtocol.MaximumData];
            while (true)
            {
                int size = 0;
                ValueWebSocketReceiveResult message;
                do
                {
                    if (size == data.Length) throw new IOException("Oversized test datagram");
                    message = await ws.ReceiveAsync(data.AsMemory(size), ct);
                    if (message.MessageType == WebSocketMessageType.Close) return;
                    if (message.MessageType != WebSocketMessageType.Binary) throw new IOException("Non-binary test datagram");
                    size += message.Count;
                } while (!message.EndOfMessage);
                var target = Volatile.Read(ref peer);
                if (target is not null && size > 0) await udp.SendAsync(data.AsMemory(0, size), target, ct);
            }
        }
    }
}
