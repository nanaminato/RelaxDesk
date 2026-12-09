using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

public static class DirectTcpCandidates
{
    private const string Offer = "direct-tcp-candidates-v1";
    private const int Maximum = 8;
    private static readonly TimeSpan RankingWindow = TimeSpan.FromMilliseconds(40);

    public static Task Send(Stream control, IPEndPoint listener, bool dualMode, CancellationToken cancellation,
        string? mappedEndpoints = null, IReadOnlyList<IPEndPoint>? discoveredEndpoints = null,
        Action<string>? diagnostic = null)
    {
        listener = new(HostListenAddress.Normalize(listener.Address), listener.Port);
        bool wildcard = listener.Address.Equals(IPAddress.Any) || listener.Address.Equals(IPAddress.IPv6Any);
        var (generation, snapshot) = wildcard ? LocalCandidateAddresses.Shared.Value.Read() : (0L, new[] { listener.Address });
        var addresses = snapshot.Where(address => Usable(address) &&
            (!wildcard || !IPAddress.IsLoopback(address)) &&
            (dualMode || address.AddressFamily == listener.AddressFamily)).ToArray();

        // Alternate families and then scopes within each family so a long list of
        // temporary addresses cannot consume all of the v1 offer's slots.
        var families = addresses.GroupBy(address => address.AddressFamily)
            .Select(family => Interleave(family.GroupBy(Classify))).ToArray();
        var local = Interleave(families).Select(address => new IPEndPoint(address, listener.Port));
        var mapped = ParseMappedEndpoints(mappedEndpoints).Concat(discoveredEndpoints ?? [])
            .Select(endpoint => new IPEndPoint(HostListenAddress.Normalize(endpoint.Address), endpoint.Port))
            .Where(endpoint => endpoint.Port != 0 && Usable(endpoint.Address) && !IPAddress.IsLoopback(endpoint.Address))
            .Distinct().Take(Maximum / 2).ToArray();
        var endpoints = mapped.Concat(local).Distinct().Take(Maximum).ToArray();
        diagnostic?.Invoke($"direct_tcp_offer generation={generation} ipv4={endpoints.Count(e => e.AddressFamily == AddressFamily.InterNetwork)} ipv6={endpoints.Count(e => e.AddressFamily == AddressFamily.InterNetworkV6)} mapped={mapped.Length}");
        return Wire.Write(control, new(Offer, Text: string.Join('\n', endpoints)), cancellation);
    }

    internal enum AddressScope { Private, Shared, Global }

    internal static AddressScope Classify(IPAddress address)
    {
        address = HostListenAddress.Normalize(address);
        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (bytes[0] & 0xfe) == 0xfc ? AddressScope.Private : AddressScope.Global;
        if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return AddressScope.Shared;
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 ? AddressScope.Private : AddressScope.Global;
    }

    private static IEnumerable<T> Interleave<T>(IEnumerable<IEnumerable<T>> groups)
    {
        var items = groups.Select(group => group.Take(Maximum).ToArray()).ToArray();
        for (int index = 0; index < Maximum; index++)
            foreach (var group in items)
                if (index < group.Length) yield return group[index];
    }

    private static IEnumerable<IPEndPoint> ParseMappedEndpoints(string? value)
    {
        if (value is not { Length: > 0 and <= 640 }) yield break;
        int accepted = 0;
        var seen = new HashSet<IPEndPoint>();
        foreach (string field in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryEndpoint(field, out var endpoint) || IPAddress.IsLoopback(endpoint.Address) || !seen.Add(endpoint)) continue;
            yield return endpoint;
            if (++accepted == Maximum / 2) yield break;
        }
    }

    public static async Task<IPEndPoint[]> Receive(Stream control, CancellationToken cancellation, string? deniedKind = null)
    {
        var offer = await Wire.Read(control, cancellation, 2048);
        if (deniedKind is not null && offer == new Packet(deniedKind)) return [];
        if (offer.Text is not { Length: <= 640 } text || offer != new Packet(Offer, Text: text))
            throw new InvalidDataException("Invalid direct TCP candidate offer");
        if (text.Length == 0) return [];
        string[] fields = text.Split('\n');
        if (fields.Length > Maximum) throw new InvalidDataException("Too many direct TCP candidates");
        var endpoints = new HashSet<IPEndPoint>();
        foreach (string field in fields)
        {
            if (!TryEndpoint(field, out var endpoint) || !endpoints.Add(endpoint))
                throw new InvalidDataException("Invalid direct TCP endpoint");
        }
        return [.. endpoints];
    }

    private static bool TryEndpoint(string field, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPEndPoint? endpoint) =>
        IPEndPoint.TryParse(field, out endpoint) && endpoint.Port != 0 && Usable(endpoint.Address) &&
        field == endpoint.ToString();

    internal static bool Usable(IPAddress address) => address.AddressFamily switch
    {
        AddressFamily.InterNetwork => address.GetAddressBytes() is [> 0 and < 224, _, _, _]
            and not [169, 254, _, _],
        AddressFamily.InterNetworkV6 => !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6Multicast &&
            !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv4MappedToIPv6 && address.ScopeId == 0 &&
            (IPAddress.IsLoopback(address) || address.GetAddressBytes().AsSpan(0, 12).ContainsAnyExcept((byte)0)),
        _ => false
    };

    internal static bool IsAdvertisable(IPAddress address) => Usable(address) && !IPAddress.IsLoopback(address);

    internal sealed record VerifiedPath(SslStream Stream, TimeSpan TcpConnectDuration, IPEndPoint? Endpoint = null);

    internal static async Task<VerifiedPath?> Probe(IPEndPoint[] endpoints, string fingerprint, CancellationToken cancellation,
        bool allowLoopbackForTests = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(900));
        return await RankVerified(endpoints.Where(endpoint => IsAdvertisable(endpoint.Address) ||
            allowLoopbackForTests && IPAddress.IsLoopback(endpoint.Address)).Select(DialPinned).ToList(), deadline, cancellation);

        async Task<VerifiedPath?> DialPinned(IPEndPoint endpoint)
        {
            var socket = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
            SslStream? tls = null;
            try
            {
                long started = Stopwatch.GetTimestamp();
                await socket.ConnectAsync(endpoint, deadline.Token);
                TimeSpan connectDuration = Stopwatch.GetElapsedTime(started);
                tls = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
                    certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, deadline.Token);
                return new(tls, connectDuration, endpoint);
            }
            catch (Exception error) when (error is SocketException or IOException or AuthenticationException or OperationCanceledException)
            {
                tls?.Dispose();
                socket.Dispose();
                return null;
            }
        }
    }

    internal static async Task<VerifiedPath?> RankVerified(List<Task<VerifiedPath?>> pending,
        CancellationTokenSource deadline, CancellationToken cancellation)
    {
        VerifiedPath? best = null;
        Task? rankingDeadline = null;
        bool retained = false;
        try
        {
            while (pending.Count != 0)
            {
                var next = Task.WhenAny(pending);
                if (rankingDeadline is not null && await Task.WhenAny(next, rankingDeadline) != next) break;
                var completed = await next;
                pending.Remove(completed);
                if (await completed is not { } verified) continue;
                rankingDeadline ??= Task.Delay(RankingWindow, deadline.Token);
                if (best is null || verified.TcpConnectDuration < best.TcpConnectDuration)
                {
                    best?.Stream.Dispose();
                    best = verified;
                }
                else verified.Stream.Dispose();
            }
            cancellation.ThrowIfCancellationRequested();
            retained = true;
            return best;
        }
        finally
        {
            if (!retained) best?.Stream.Dispose();
            await deadline.CancelAsync();
            foreach (var attempt in pending) (await attempt)?.Stream.Dispose();
        }
    }
}
