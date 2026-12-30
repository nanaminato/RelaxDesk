#if VIDEO_LAB
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Mobile;

// Only the Debug lab app: ADB reverse carries a length-prefixed stream.
// QUIC still terminates on this tablet. N90 applies impairment to datagrams.
internal sealed class VideoLabUsb : IAsyncDisposable
{
    private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 48200));
    private readonly TcpClient wire = new() { NoDelay = true };
    private readonly CancellationTokenSource stop = new();
    private Task? pumps;
    private IPEndPoint? client;
    public int Uploaded { get; private set; }
    public int Received { get; private set; }

    public async Task Open(string ticket, CancellationToken ct)
    {
        await wire.ConnectAsync(IPAddress.Loopback, 48201, ct);
        await wire.GetStream().WriteAsync(Convert.FromHexString(ticket), ct);
        udp.Client.ReceiveBufferSize = 512 * 1024;
        pumps = Task.WhenAll(Upload(stop.Token), Download(stop.Token));
    }

    private async Task Upload(CancellationToken ct)
    {
        byte[] packet = new byte[2048 + 2];
        while (true)
        {
            var message = await udp.ReceiveAsync(ct);
            if (!IPAddress.IsLoopback(message.RemoteEndPoint.Address) || message.Buffer.Length is 0 or > 2048) continue;
            // A new QUIC probe opens a fresh source port after TCP fallback.
            Uploaded++;
            Volatile.Write(ref client, message.RemoteEndPoint);
            BinaryPrimitives.WriteUInt16BigEndian(packet, (ushort)message.Buffer.Length);
            message.Buffer.CopyTo(packet, 2);
            await wire.GetStream().WriteAsync(packet.AsMemory(0, message.Buffer.Length + 2), ct);
        }
    }

    private async Task Download(CancellationToken ct)
    {
        var stream = wire.GetStream();
        byte[] packet = new byte[2048];
        while (true)
        {
            await stream.ReadExactlyAsync(packet.AsMemory(0, 2), ct);
            int size = BinaryPrimitives.ReadUInt16BigEndian(packet);
            if (size is 0 or > 2048) throw new InvalidDataException("Invalid lab datagram length");
            await stream.ReadExactlyAsync(packet.AsMemory(0, size), ct);
            Received++;
            if (Volatile.Read(ref client) is { } destination)
                await udp.SendAsync(packet.AsMemory(0, size), destination, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            if (pumps is not null) await pumps;
        }
        catch (OperationCanceledException) when (pumps?.IsCanceled == true) { }
        finally
        {
            wire.Dispose();
            udp.Dispose();
            stop.Dispose();
        }
    }
}
#endif
