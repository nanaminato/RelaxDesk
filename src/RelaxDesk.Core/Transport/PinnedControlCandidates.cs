using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Core.Transport;

internal static class PinnedControlCandidates
{
    internal sealed record Path(SslStream Stream, IPAddress Address, int Port, ConnectionEndpoint Source) : IDisposable
    {
        public bool GenerationBound { get; init; }
        public void Dispose() => Stream.Dispose();
    }

    internal static async Task<Path?> Probe(IEnumerable<ConnectionEndpoint> endpoints, string fingerprint,
        CancellationToken cancellation, Func<ConnectionEndpoint, bool>? isEligible = null,
        Func<ConnectionEndpoint, CancellationToken>? expires = null, AddressFamilyPreference preference = AddressFamilyPreference.PreferIPv6,
        bool directOnly = false, Action<string>? report = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        stop.CancelAfter(TimeSpan.FromMilliseconds(900));
        var transport = new DirectTcpSessionTransport(preference);
        // At most one cached hint, the primary endpoint and 15 manually configured alternatives.
        // DNS names with no permitted answers must not spend a dial slot.
        var sources = endpoints.Distinct().Take(DirectEndpointList.MaximumAdditional + 2).ToArray();
        int filtered = 0, eligible = 0;
        Path? winner = null;
        var rejectedEndpoints = new ConcurrentDictionary<ConnectionEndpoint, byte>();
        bool retained = false;
        try
        {
            try
            {
                await Parallel.ForEachAsync(sources,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop.Token },
                    async (endpoint, token) =>
                    {
                        if (isEligible?.Invoke(endpoint) == false) return;
                        var expiry = expires?.Invoke(endpoint) ?? default;
                        using var linked = expiry.CanBeCanceled
                            ? CancellationTokenSource.CreateLinkedTokenSource(token, expiry) : null;
                        token = linked?.Token ?? token;
                        Path? path = null;
                        try
                        {
                            IPAddress[] addresses = IPAddress.TryParse(endpoint.Address, out var literal) ? [literal] :
                                await Dns.GetHostAddressesAsync(endpoint.Address, token);
                            if (addresses.Length == 0) return;
                            addresses = preference.Order(addresses);
                            if (addresses.Length == 0)
                            {
                                Interlocked.Increment(ref filtered);
                                return;
                            }
                            if (Interlocked.Increment(ref eligible) > DirectEndpointList.MaximumAdditional + 1) return;
                            var families = addresses.GroupBy(address => address.AddressFamily).Select(group => group.ToArray()).ToArray();
                            path = addresses.Length > 1
                                ? await DirectTcpSessionTransport.RaceFamilies(families, DialPinned, token)
                                : await DialPinned(addresses, token);
                            if (isEligible?.Invoke(endpoint) == false) return;
                            if (Interlocked.CompareExchange(ref winner, path, null) is null)
                            {
                                path = null;
                                await stop.CancelAsync();
                            }
                        }
                        catch (Exception error) when (error is SocketException or IOException or AuthenticationException or OperationCanceledException) { }
                        finally { path?.Dispose(); }

                        async Task<Path> DialPinned(IPAddress[] family, CancellationToken dialToken)
                        {
                            foreach (var address in family)
                            {
                                dialToken.ThrowIfCancellationRequested();
                                SslStream? tls = null;
                                try
                                {
                                    var candidate = await transport.OpenAsync(address.ToString(), endpoint.Port,
                                        SessionStreamKind.Control, dialToken);
                                    tls = new SslStream(candidate.Stream, false, (_, certificate, _, _) =>
                                    {
                                        bool matches = certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint;
                                        if (!matches && isEligible?.Invoke(endpoint) != false)
                                            rejectedEndpoints.TryAdd(endpoint, 0);
                                        return matches;
                                    });
                                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                                    {
                                        TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                                    }, dialToken);
                                    var verified = new Path(tls, candidate.DirectPeerAddress!, endpoint.Port, endpoint)
                                    {
                                        GenerationBound = expiry.CanBeCanceled
                                    };
                                    tls = null;
                                    return verified;
                                }
                                catch (Exception error) when (error is SocketException or IOException or AuthenticationException) { }
                                finally { tls?.Dispose(); }
                            }
                            throw new SocketException((int)SocketError.HostUnreachable);
                        }
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            cancellation.ThrowIfCancellationRequested();
            if (winner is null && rejectedEndpoints.Keys.Any(endpoint => isEligible?.Invoke(endpoint) != false))
                throw new AuthenticationException("A direct endpoint presented an unexpected Host certificate.");
            if (directOnly && filtered > 0 && filtered == sources.Length)
                throw new DirectAddressFamilyUnavailableException();
            report?.Invoke(winner is not null ? "verified" : stop.IsCancellationRequested ? "timeout" :
                sources.Length > 0 && sources.All(source => isEligible?.Invoke(source) == false) ? "generation_expired" : "empty");
            retained = true;
            return winner;
        }
        finally
        {
            if (!retained) winner?.Stream.Dispose();
        }
    }
}
