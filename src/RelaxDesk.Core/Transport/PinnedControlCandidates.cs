using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace RelaxDesk.Core;

internal static class PinnedControlCandidates
{
    internal sealed record Path(SslStream Stream, IPAddress Address, int Port, ConnectionEndpoint Source) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }

    internal static async Task<Path?> Probe(IEnumerable<ConnectionEndpoint> endpoints, string fingerprint,
        CancellationToken cancellation, Func<ConnectionEndpoint, bool>? isEligible = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        stop.CancelAfter(TimeSpan.FromMilliseconds(900));
        Path? winner = null;
        int rejectedCertificate = 0;
        bool retained = false;
        try
        {
            try
            {
                await Parallel.ForEachAsync(endpoints.Distinct().Take(16),
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop.Token },
                    async (endpoint, token) =>
                    {
                        if (isEligible?.Invoke(endpoint) == false) return;
                        Path? path = null;
                        try
                        {
                            IPAddress[] addresses = IPAddress.TryParse(endpoint.Address, out var literal) ? [literal] :
                                await Dns.GetHostAddressesAsync(endpoint.Address, token);
                            var families = addresses.GroupBy(address => address.AddressFamily).Select(group => group.ToArray()).ToArray();
                            path = families.Length > 1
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
                                    var candidate = await DirectTcpSessionTransport.Instance.OpenAsync(address.ToString(), endpoint.Port,
                                        SessionStreamKind.Control, dialToken);
                                    tls = new SslStream(candidate.Stream, false, (_, certificate, _, _) =>
                                    {
                                        bool matches = certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint;
                                        if (!matches && isEligible?.Invoke(endpoint) != false)
                                            Interlocked.Exchange(ref rejectedCertificate, 1);
                                        return matches;
                                    });
                                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                                    {
                                        TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                                    }, dialToken);
                                    var verified = new Path(tls, candidate.DirectPeerAddress!, endpoint.Port, endpoint);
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
            if (winner is null && rejectedCertificate != 0)
                throw new AuthenticationException("A direct endpoint presented an unexpected Host certificate.");
            retained = true;
            return winner;
        }
        finally
        {
            if (!retained) winner?.Stream.Dispose();
        }
    }
}
