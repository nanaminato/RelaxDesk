#if WINDOWS
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Tests.Transport;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Tests.Rendezvous;

internal static class WindowsIceRelayChecks
{
    public static Task RunIdleBackgroundRecovery(string hostPath, bool tcpReconnect)
    {
        LibjuiceIceVideoPath? active = null;
        return DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6),
            WindowsQuicDatagrams.Connect, true, () => active!.Dispose(), BackgroundRecovery: true,
            TcpReconnect: tcpReconnect, BackgroundIdleSoak: true));
    }

    public static Task RunControlFallback(string hostPath, bool idleSoak = false)
    {
        LibjuiceIceVideoPath? active = null;
        return DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6), WindowsQuicDatagrams.Connect,
            true, CutUdp: idleSoak ? () => active!.Dispose() : null, RequestControl: true, ExpectQuicControl: true,
            SameSessionControlFallback: true, ControlIdleSoak: idleSoak));
    }

    public static Task RunDirectTcpThenIce(string hostPath, bool soak = false)
    {
        LibjuiceIceVideoPath? active = null;
        return DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6),
            WindowsQuicDatagrams.Connect, true, () => active!.Dispose(), BackgroundRecovery: true,
            StartWithDirectTcp: true, DirectTcpSoak: soak));
    }

    public static Task RunBackgroundNetworkChange(string hostPath)
    {
        LibjuiceIceVideoPath? active = null;
        return DeviceDirectoryChecks.Run(hostPath, new(() => LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6),
            WindowsQuicDatagrams.Connect, true, () => active!.Dispose(), BackgroundRecovery: true, InterruptHostProbe: true,
            OpenRecoveryPath: attempt =>
            {
                var path = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6) ?? throw new IOException("ICE agent missing");
                if (attempt == 0) return new TimeoutPath(path, rejectImmediately: true);
                return active = path;
            }));
    }

    public static async Task RunBackgroundRollback(string hostPath)
    {
        if (!LibjuiceIceVideoPath.Available) throw new IOException("Set RELAXDESK_ICE_LIBRARY to the built juice.dll");
        LibjuiceIceVideoPath? active = null;
        await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6), WindowsQuicDatagrams.Connect,
            true, () => active!.Dispose(), DisableBackgroundIce: true));
        Console.WriteLine("PASS background ICE rollback retains startup ICE, pinned QUIC video, and the approved Relay session");
    }

    public static async Task RunDelayedBackgroundRecovery(string hostPath, bool injectLoss = false)
    {
        if (!LibjuiceIceVideoPath.Available) throw new IOException("Set RELAXDESK_ICE_LIBRARY to the built juice.dll");
        LibjuiceIceVideoPath? active = null;
        var hops = new List<DelayedDatagramHop>();
        try
        {
            await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6),
                (endpoint, certificate) =>
                {
                    var hop = new DelayedDatagramHop(endpoint);
                    hops.Add(hop);
                    return WindowsQuicDatagrams.Connect(hop.Endpoint, certificate);
                }, true, injectLoss ? null : () => active!.Dispose(), BackgroundRecovery: true,
                ValidateRecovered: async (viewer, ct) =>
                {
                    var hop = hops[^1];
                    long injectionAt = Stopwatch.GetTimestamp();
                    hop.SetDelay(180);
                    if (injectLoss) hop.SetDownstreamLossInterval(50);
                    var observed = Stopwatch.StartNew();
                    int frames = 0;
                    MediaFrame? fallback = null;
                    do
                    {
                        var frame = await viewer.Video.Read(ct);
                        if (frame.Data.Length == 0)
                            throw new IOException("The delayed ICE path produced an empty frame");
                        if (injectLoss && viewer.Video.TransportName == "TCP/TLS")
                        {
                            fallback = frame;
                            break;
                        }
                        if (viewer.Video.TransportName != "UDP")
                            throw new IOException("A continuously progressing delayed ICE path fell back early");
                        frames++;
                    }
                    while (observed.Elapsed < TimeSpan.FromSeconds(4));
                    // The loss case measures recovery even when partial delivery lowers UDP frame throughput.
                    if (!injectLoss && frames < 10 || hop.DelayedDownstream == 0 || hop.DelayedUpstream == 0 || hop.Dropped != 0 ||
                        injectLoss && hop.InjectedDownstreamDrops == 0)
                        throw new IOException($"Delayed ICE observation failed: frames={frames}, down={hop.DelayedDownstream}, up={hop.DelayedUpstream}, proxy_drops={hop.Dropped}, injected_drops={hop.InjectedDownstreamDrops}");
                    if (injectLoss)
                    {
                        bool fellBackUnderLoss = fallback is not null;
                        long? cutAt = null;
                        if (fallback is null)
                        {
                            cutAt = Stopwatch.GetTimestamp();
                            active!.Dispose();
                            do { fallback = await viewer.Video.Read(ct); } while (viewer.Video.TransportName == "UDP");
                        }
                        if (!fallback.KeyFrame || fallback.Data.Length == 0 || viewer.Video.TransportName != "TCP/TLS" ||
                            viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
                            throw new IOException("The lossy ICE path did not restore a Relay keyframe");
                        long recoveredAt = Stopwatch.GetTimestamp();
                        Console.WriteLine($"PASS lossy ICE restored a Relay keyframe: loss_triggered={fellBackUnderLoss} reason={viewer.VideoFallback} udp_frames={frames} injected_drops={hop.InjectedDownstreamDrops}");
                        Console.WriteLine("ADAPTIVE_LOSS_SAMPLE " + JsonSerializer.Serialize(new
                        {
                            Trigger = fellBackUnderLoss ? "loss" : "forced-cut",
                            InjectionToRelayFrameMs = Stopwatch.GetElapsedTime(injectionAt, recoveredAt).TotalMilliseconds,
                            CutToRelayFrameMs = cutAt is long cut ? Stopwatch.GetElapsedTime(cut, recoveredAt).TotalMilliseconds : (double?)null,
                            ViewerFallbackReason = viewer.VideoFallback,
                            UdpFrames = frames,
                            InjectedDownstreamDrops = hop.InjectedDownstreamDrops,
                            QueueDrops = hop.Dropped
                        }));
                        return;
                    }
                    Console.WriteLine($"PASS recovered ICE survives 180 ms delay in each direction: frames={frames} delayed_down={hop.DelayedDownstream} delayed_up={hop.DelayedUpstream} injected_drops={hop.InjectedDownstreamDrops}");
                }));
        }
        finally
        {
            foreach (var hop in hops) await hop.DisposeAsync();
        }
    }

    public static async Task RunBackgroundRecovery(string hostPath)
    {
        if (!LibjuiceIceVideoPath.Available) throw new IOException("Set RELAXDESK_ICE_LIBRARY to the built juice.dll");
        await CheckStunRotation();
        LibjuiceIceVideoPath? active = null;
        await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6), WindowsQuicDatagrams.Connect,
            true, () => active!.Dispose(), BackgroundRecovery: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6), WindowsQuicDatagrams.Connect,
            true, () => active!.Dispose(), BackgroundRecovery: true, TcpReconnect: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => new TimeoutPath(LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6) ??
            throw new IOException("ICE agent missing"), rejectImmediately: true), WindowsQuicDatagrams.Connect,
            false, BackgroundRecovery: true));
    }

    public static async Task Run(string hostPath)
    {
        if (!LibjuiceIceVideoPath.Available) throw new IOException("Set RELAXDESK_ICE_LIBRARY to the built juice.dll");
        await CheckStun();
        await CheckHostCandidates();
        await CheckLateStun();
        await CheckIpv6();
        LibjuiceIceVideoPath? active = null;
        await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6), WindowsQuicDatagrams.Connect,
            true, () => active!.Dispose(), RequestFile: true, ExpectQuicFile: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6),
            (endpoint, certificate) => new FileUnavailable(WindowsQuicDatagrams.Connect(endpoint, certificate)),
            true, RequestFile: true, RequestControl: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => active = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6), WindowsQuicDatagrams.Connect,
            true, () => active!.Dispose(), RequestFile: true, ExpectQuicFile: true, RequestControl: true, ExpectQuicControl: true));
        await DeviceDirectoryChecks.Run(hostPath, new(() => new TimeoutPath(LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6) ??
            throw new IOException("ICE agent missing")), WindowsQuicDatagrams.Connect, false));
        await RunBackgroundRecovery(hostPath);
    }

    static async Task CheckIpv6()
    {
        if (!Socket.OSSupportsIPv6) throw new IOException("IPv6 is required for the Windows ICE acceptance test");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var first = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, (IPEndPoint)sender.Client.LocalEndPoint!, null, 3478, "::1");
        using var second = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, (IPEndPoint)receiver.Client.LocalEndPoint!, null, 3478, "::1");
        var descriptions = await Task.WhenAll(first.Gather(deadline.Token), second.Gather(deadline.Token));
        string Filter(string? description)
        {
            string? filtered = IceVideoProtocol.FilterLoopbackProbe(description);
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
        using var local = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, null, null, 3478, "127.0.0.1");
        string? localDescription = IceVideoProtocol.FilterLoopbackProbe(await local.Gather(localDeadline.Token));
        if (localDescription is null || !localDescription.Contains(" typ host", StringComparison.Ordinal))
            throw new IOException("ICE returned no host candidates after native gathering completed");

        using var silence = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)silence.Client.LocalEndPoint!).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var pending = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, null, "127.0.0.1", port, "127.0.0.1");
        var description = pending.Gather(deadline.Token);
        await silence.ReceiveAsync(deadline.Token);
        string? partial = IceVideoProtocol.FilterLoopbackProbe(await description);
        if (partial is null || !partial.Contains(" typ host", StringComparison.Ordinal) || partial.Contains(" typ srflx", StringComparison.Ordinal))
            throw new IOException("Unanswered STUN suppressed the available host candidates");
        Console.WriteLine("PASS native ICE completion skips the STUN wait and unanswered STUN retains host candidates");
    }

    static async Task CheckStunRotation()
    {
        using var primary = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)primary.Client.LocalEndPoint!).Port;
        using var backup = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), port));
        const string fallbackVariable = "RELAXDESK_STUN_FALLBACK_HOSTS";
        const string portVariable = "RELAXDESK_STUN_PORT";
        string? oldFallbacks = Environment.GetEnvironmentVariable(fallbackVariable);
        string? oldPort = Environment.GetEnvironmentVariable(portVariable);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            Environment.SetEnvironmentVariable(fallbackVariable, "127.0.0.2");
            Environment.SetEnvironmentVariable(portVariable, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            for (int index = 0; index < 2; index++)
            {
                using var agent = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6, stunOverride: "127.0.0.1", stunAttempt: index) ??
                    throw new IOException("ICE agent missing");
                var gather = agent.Gather(deadline.Token);
                var server = index == 0 ? primary : backup;
                var request = await server.ReceiveAsync(deadline.Token);
                await ReplyToStun(server, request, deadline.Token);
                if (IceVideoProtocol.FilterDescription(await gather)?.Contains(
                    $"198.51.100.23 {request.RemoteEndPoint.Port} typ srflx", StringComparison.Ordinal) != true)
                    throw new IOException("Selected STUN node did not yield a reflexive candidate for this ICE socket");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(fallbackVariable, oldFallbacks);
            Environment.SetEnvironmentVariable(portVariable, oldPort);
        }
        Console.WriteLine("PASS native ICE rotation gathers reflexive candidates through the primary and backup STUN nodes");
    }

    static async Task CheckStun()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)server.Client.LocalEndPoint!).Port;
        using var agent = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, null, "127.0.0.1", port, "127.0.0.1");
        var description = agent.Gather(deadline.Token);
        var request = await server.ReceiveAsync(deadline.Token);
        await ReplyToStun(server, request, deadline.Token);
        string? sdp = IceVideoProtocol.FilterDescription(await description);
        if (sdp is null || !sdp.Contains($"198.51.100.23 {request.RemoteEndPoint.Port} typ srflx", StringComparison.Ordinal))
            throw new IOException("ICE gathering did not return the reflexive STUN candidate on its bound UDP port");
        Console.WriteLine("PASS libjuice STUN binding and server-reflexive candidate from the ICE socket");
    }

    static async Task ReplyToStun(UdpClient server, UdpReceiveResult request, CancellationToken cancellation)
    {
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
        await server.SendAsync(response.AsMemory(), request.RemoteEndPoint, cancellation);
    }

    static async Task CheckLateStun()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var stun = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var local = new ObservedPath(new(AddressFamilyPreference.PreferIPv6, null, "127.0.0.1", (ushort)((IPEndPoint)stun.Client.LocalEndPoint!).Port, "127.0.0.1"));
        using var remote = new ObservedPath(new(AddressFamilyPreference.PreferIPv6, null, null, 3478, "127.0.0.1"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var exchanges = Task.WhenAll(
            IceVideoProtocol.ExchangeLoopbackProbe(client.GetStream(), local, token),
            IceVideoProtocol.ExchangeLoopbackProbe(peer.GetStream(), remote, token));
        var request = await stun.ReceiveAsync(token);
        var initial = await local.Initial.Task.WaitAsync(token);
        if (initial.Complete || initial.Description?.Contains(" typ srflx", StringComparison.Ordinal) != false)
            throw new IOException("The withheld STUN response unexpectedly appeared in the initial snapshot");
        await ReplyToStun(stun, request, token);
        if (!(await exchanges).All(success => success) ||
            remote.NominatedDescription?.Contains($"198.51.100.23 {request.RemoteEndPoint.Port} typ srflx",
                StringComparison.Ordinal) != true)
            throw new IOException("ICE refresh did not deliver the late candidate from the original UDP socket");
        Console.WriteLine("PASS negotiated ICE refresh forwards a late STUN candidate from the original socket");
    }

    sealed class ObservedPath(LibjuiceIceVideoPath path) : IIceVideoPath, IIceCandidateRefresh
    {
        public TaskCompletionSource<IceCandidateSnapshot> Initial { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? NominatedDescription { get; private set; }
        public IPEndPoint LocalProxy => path.LocalProxy;
        public Task<string?> Gather(CancellationToken cancellation) => path.Gather(cancellation);
        public async Task<IceCandidateSnapshot> GatherInitial(CancellationToken cancellation)
        {
            var result = await ((IIceCandidateRefresh)path).GatherInitial(cancellation);
            Initial.SetResult(result);
            return result;
        }
        public Task<string?> Refresh(CancellationToken cancellation) => ((IIceCandidateRefresh)path).Refresh(cancellation);
        public Task<bool> Nominate(string description, CancellationToken cancellation)
        {
            NominatedDescription = description;
            return path.Nominate(description, cancellation);
        }
        public void Dispose() => path.Dispose();
    }

    sealed class TimeoutPath(IIceVideoPath path, bool rejectImmediately = false) : IIceVideoPath
    {
        public IPEndPoint LocalProxy => path.LocalProxy;
        public Task<string?> Gather(CancellationToken cancellation) => path.Gather(cancellation);
        public async Task<bool> Nominate(string description, CancellationToken cancellation)
        {
            if (!rejectImmediately) await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return false;
        }
        public void Dispose() => path.Dispose();
    }

    sealed class FileUnavailable(IQuicDatagrams datagrams) : IQuicDatagrams, IQuicReliableStreams, IQuicPathStatistics
    {
        // A deliberately high reported RTT must not put TCP connect duration on the same scale.
        public QuicPathStatistics? ReadPathStatistics() => new(1_000_000, 0, 0, 0, 0);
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
