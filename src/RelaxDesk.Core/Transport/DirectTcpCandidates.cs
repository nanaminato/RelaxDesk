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

    public static Task Send(Stream control, IPEndPoint listener, bool dualMode, CancellationToken cancellation,
        string? mappedEndpoints = null)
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
        var endpoints = ParseMappedEndpoints(mappedEndpoints).Concat(local).Distinct().Take(Maximum);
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

    internal static async Task<SslStream?> Probe(IPEndPoint[] endpoints, string fingerprint, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(900));
        var attempts = endpoints.Select(DialPinned).ToList();
        try
        {
            while (attempts.Count != 0)
            {
                var completed = await Task.WhenAny(attempts);
                attempts.Remove(completed);
                if (await completed is { } verified)
                {
                    if (!cancellation.IsCancellationRequested) return verified;
                    verified.Dispose();
                    break;
                }
            }
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            await deadline.CancelAsync();
            foreach (var attempt in attempts) (await attempt)?.Dispose();
        }

        async Task<SslStream?> DialPinned(IPEndPoint endpoint)
        {
            var socket = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
            SslStream? tls = null;
            try
            {
                await socket.ConnectAsync(endpoint, deadline.Token);
                tls = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
                    certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, deadline.Token);
                return tls;
            }
            catch (Exception error) when (error is SocketException or IOException or AuthenticationException or OperationCanceledException)
            {
                tls?.Dispose();
                socket.Dispose();
                return null;
            }
        }
    }
}
