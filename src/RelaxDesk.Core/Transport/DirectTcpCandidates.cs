using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace RelaxDesk.Core;

public static class DirectTcpCandidates
{
    const string Offer = "direct-tcp-candidates-v1";
    const int Maximum = 8;
    static readonly TimeSpan RankingWindow = TimeSpan.FromMilliseconds(40);

    public static Task Send(Stream control, IPEndPoint listener, bool dualMode, CancellationToken cancellation,
        string? mappedEndpoints = null, IReadOnlyList<IPEndPoint>? discoveredEndpoints = null)
    {
        bool wildcard = listener.Address.Equals(IPAddress.Any) || listener.Address.Equals(IPAddress.IPv6Any);
        IPAddress[] addresses;
        try
        {
            addresses = wildcard
                ? NetworkInterface.GetAllNetworkInterfaces().Where(network => network.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(network => network.GetIPProperties().UnicastAddresses).Select(address => address.Address)
                    .Where(address => !IPAddress.IsLoopback(address) && (dualMode || address.AddressFamily == listener.AddressFamily))
                    .Where(Usable).Distinct().ToArray()
                : Usable(listener.Address) ? [listener.Address] : [];
        }
        catch (NetworkInformationException) { addresses = []; }

        var preferred = dualMode ? addresses.GroupBy(address => address.AddressFamily).SelectMany(family => family.Take(Maximum / 2)) : addresses;
        var local = preferred.Concat(addresses).Select(address => new IPEndPoint(address, listener.Port));
        var mapped = ParseMappedEndpoints(mappedEndpoints).Concat(discoveredEndpoints ?? [])
            .Where(endpoint => endpoint.Port != 0 && Usable(endpoint.Address) && !IPAddress.IsLoopback(endpoint.Address))
            .Distinct().Take(Maximum / 2);
        var endpoints = mapped.Concat(local).Distinct().Take(Maximum);
        return Wire.Write(control, new(Offer, Text: string.Join('\n', endpoints)), cancellation);
    }

    static IEnumerable<IPEndPoint> ParseMappedEndpoints(string? value)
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

    public static async Task<IPEndPoint[]> Receive(Stream control, CancellationToken cancellation)
    {
        var offer = await Wire.Read(control, cancellation, 2048);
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

    static bool TryEndpoint(string field, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPEndPoint? endpoint) =>
        IPEndPoint.TryParse(field, out endpoint) && endpoint.Port != 0 && Usable(endpoint.Address) &&
        field == endpoint.ToString();

    static bool Usable(IPAddress address) => address.AddressFamily switch
    {
        AddressFamily.InterNetwork => address.GetAddressBytes()[0] is > 0 and < 224,
        AddressFamily.InterNetworkV6 => !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6Multicast &&
            !address.IsIPv6LinkLocal && !address.IsIPv4MappedToIPv6 && address.ScopeId == 0,
        _ => false
    };

    internal sealed record VerifiedPath(SslStream Stream, TimeSpan ConnectRtt);

    internal static bool PreferTcp(TimeSpan tcpRtt, QuicPathStatistics? quic)
    {
        if (quic is not { RttMicroseconds: > 0 } path || tcpRtt <= TimeSpan.Zero) return false;
        double difference = path.RttMicroseconds - tcpRtt.TotalMicroseconds;
        return difference >= Math.Max(10_000, path.RttMicroseconds / 4d);
    }

    internal static async Task<VerifiedPath?> Probe(IPEndPoint[] endpoints, string fingerprint, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(900));
        return await RankVerified(endpoints.Select(DialPinned).ToList(), deadline, cancellation);

        async Task<VerifiedPath?> DialPinned(IPEndPoint endpoint)
        {
            var socket = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
            SslStream? tls = null;
            try
            {
                long started = Stopwatch.GetTimestamp();
                await socket.ConnectAsync(endpoint, deadline.Token);
                TimeSpan rtt = Stopwatch.GetElapsedTime(started);
                tls = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
                    certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, deadline.Token);
                return new(tls, rtt);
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
                if (best is null || verified.ConnectRtt < best.ConnectRtt)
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
