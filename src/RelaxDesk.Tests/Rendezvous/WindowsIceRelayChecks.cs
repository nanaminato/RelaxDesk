#if WINDOWS
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core;
using RelaxDesk.Windows;

internal static class WindowsIceRelayChecks
{
    public static async Task Run(string hostPath)
    {
        if (!LibjuiceIceVideoPath.Available) throw new IOException("Set RELAXDESK_ICE_LIBRARY to the built juice.dll");
        await CheckStun();
        await CheckHostCandidates();
        await CheckIpv6();
        LibjuiceIceVideoPath? active = null;
        await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(), WindowsQuicDatagrams.Connect,
            true, () => active!.Dispose(), RequestFile: true, ExpectQuicFile: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => LibjuiceIceVideoPath.TryOpen(),
            (endpoint, certificate) => new FileUnavailable(WindowsQuicDatagrams.Connect(endpoint, certificate)),
            true, RequestFile: true, RequestControl: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(), WindowsQuicDatagrams.Connect,
            true, () => active!.Dispose(), RequestFile: true, ExpectQuicFile: true, RequestControl: true, ExpectQuicControl: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => new TimeoutPath(LibjuiceIceVideoPath.TryOpen() ??
            throw new IOException("ICE agent missing")), WindowsQuicDatagrams.Connect, false));
    }

    static async Task CheckIpv6()
    {
        if (!Socket.OSSupportsIPv6) throw new IOException("IPv6 is required for the Windows ICE acceptance test");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var first = new LibjuiceIceVideoPath((IPEndPoint)sender.Client.LocalEndPoint!, null, 3478, "::1");
        using var second = new LibjuiceIceVideoPath((IPEndPoint)receiver.Client.LocalEndPoint!, null, 3478, "::1");
        var descriptions = await Task.WhenAll(first.Gather(deadline.Token), second.Gather(deadline.Token));
        string Filter(string? description)
        {
            string? filtered = IceVideoProtocol.FilterDescription(description);
            if (filtered is null || !filtered.Contains(" ::1 ", StringComparison.Ordinal))
                throw new IOException("ICE did not advertise the bound IPv6 candidate");
            return filtered;
        }
        var nominated = await Task.WhenAll(first.Nominate(Filter(descriptions[1]), deadline.Token),
            second.Nominate(Filter(descriptions[0]), deadline.Token));
        if (!nominated.All(value => value)) throw new IOException("ICE did not nominate the IPv6 pair");
        byte[] marker = [41, 67, 89];
        await sender.SendAsync(marker.AsMemory(), first.LocalProxy, deadline.Token);
        if (!(await receiver.ReceiveAsync(deadline.Token)).Buffer.AsSpan().SequenceEqual(marker))
            throw new IOException("ICE IPv6 candidate pair did not preserve UDP payload");
        Console.WriteLine("PASS IPv6 ICE candidate pair forwards datagrams between the transport bridges");
    }

    static async Task CheckHostCandidates()
    {
        using var localDeadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        using var local = new LibjuiceIceVideoPath(null, null, 3478, "127.0.0.1");
        string? localDescription = IceVideoProtocol.FilterDescription(await local.Gather(localDeadline.Token));
        if (localDescription is null || !localDescription.Contains(" typ host", StringComparison.Ordinal))
            throw new IOException("ICE returned no host candidates after native gathering completed");

        using var silence = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)silence.Client.LocalEndPoint!).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var pending = new LibjuiceIceVideoPath(null, "127.0.0.1", port, "127.0.0.1");
        var description = pending.Gather(deadline.Token);
        await silence.ReceiveAsync(deadline.Token);
        string? partial = IceVideoProtocol.FilterDescription(await description);
        if (partial is null || !partial.Contains(" typ host", StringComparison.Ordinal) || partial.Contains(" typ srflx", StringComparison.Ordinal))
            throw new IOException("Unanswered STUN suppressed the available host candidates");
        Console.WriteLine("PASS native ICE completion skips the STUN wait and unanswered STUN retains host candidates");
    }

    static async Task CheckStun()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)server.Client.LocalEndPoint!).Port;
        using var agent = new LibjuiceIceVideoPath(null, "127.0.0.1", port, "127.0.0.1");
        var description = agent.Gather(deadline.Token);
        var request = await server.ReceiveAsync(deadline.Token);
        if (request.Buffer.Length < 20 || BinaryPrimitives.ReadUInt16BigEndian(request.Buffer) != 1 ||
            BinaryPrimitives.ReadUInt32BigEndian(request.Buffer.AsSpan(4)) != 0x2112a442)
            throw new IOException("Expected STUN Binding request");
        byte[] response = new byte[32];
        request.Buffer.AsSpan(0, 20).CopyTo(response);
        BinaryPrimitives.WriteUInt16BigEndian(response, 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2), 12);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(20), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(22), 8);
        response[25] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(26), (ushort)(request.RemoteEndPoint.Port ^ 0x2112));
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(28), 0xc6336417 ^ 0x2112a442);
        await server.SendAsync(response.AsMemory(), request.RemoteEndPoint, deadline.Token);
        string? sdp = IceVideoProtocol.FilterDescription(await description);
        if (sdp is null || !sdp.Contains($"198.51.100.23 {request.RemoteEndPoint.Port} typ srflx", StringComparison.Ordinal))
            throw new IOException("ICE gathering did not return the reflexive STUN candidate on its bound UDP port");
        Console.WriteLine("PASS libjuice STUN binding and server-reflexive candidate from the ICE socket");
    }

    sealed class TimeoutPath(IIceVideoPath path) : IIceVideoPath
    {
        public IPEndPoint LocalProxy => path.LocalProxy;
        public Task<string?> Gather(CancellationToken cancellation) => path.Gather(cancellation);
        public async Task<bool> Nominate(string description, CancellationToken cancellation)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return false;
        }
        public void Dispose() => path.Dispose();
    }

    sealed class FileUnavailable(IQuicDatagrams datagrams) : IQuicDatagrams, IQuicReliableStreams
    {
        public Task<int> WaitForBudget(CancellationToken cancellation) => datagrams.WaitForBudget(cancellation);
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation) => datagrams.SendAsync(data, cancellation);
        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation) => datagrams.ReceiveAsync(cancellation);
        public void EnableReliableStreams() => throw new NotSupportedException();
        public ValueTask<Stream> AcceptReliableStream(CancellationToken cancellation, ushort? priority = null) => throw new NotSupportedException();
        public ValueTask<Stream> OpenReliableStream(CancellationToken cancellation, ushort? priority = null) => throw new IOException("Injected QUIC file open failure");
        public void Dispose() => datagrams.Dispose();
    }
}
#endif
