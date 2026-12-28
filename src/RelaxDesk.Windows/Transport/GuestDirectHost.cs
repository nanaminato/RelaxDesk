using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Windows.Transport;

public static class GuestDirectHost
{
    public static async Task Serve(DeviceRelayTarget target, IPEndPoint listener, Func<ECDsa> openIdentity,
        Func<CancellationToken, Task<bool>> consent, CancellationToken ct)
    {
        // The destination is fixed by the local sharing process. Never use an address from signaling.
        var local = new IPEndPoint(listener.Address.Equals(IPAddress.Any) ? IPAddress.Loopback :
            listener.Address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : listener.Address, listener.Port);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ServeOne(target, local, openIdentity, consent, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or
                WebSocketException or CryptographicException or AuthenticationException or JsonException or
                InvalidDataException or HttpRequestException or FormatException or DllNotFoundException or EntryPointNotFoundException)
            {
                System.Diagnostics.Trace.TraceInformation("Guest P2P ended: {0}", e.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }

    private static async Task ServeOne(DeviceRelayTarget target, IPEndPoint local, Func<ECDsa> openIdentity,
        Func<CancellationToken, Task<bool>> consent, CancellationToken ct)
    {
        using var identity = openIdentity();
        using var certificate = SessionCertificate.CreateWithPkcs12(out var pfx, out var password);
        WindowsQuicDatagrams quic;
        try
        {
            quic = WindowsQuicDatagrams.ReadTlsProvider() == QuicTlsProvider.OpenSsl
                ? WindowsQuicDatagrams.ListenWithPkcs12(IPAddress.Loopback, certificate, pfx, password)
                : WindowsQuicDatagrams.Listen(IPAddress.Loopback, certificate);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            CryptographicOperations.ZeroMemory(password);
        }
        using (quic)
        using (var ice = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6, new(IPAddress.Loopback, quic.Port))
            ?? throw new IOException("Host ICE unavailable"))
        {
            var binding = await GuestSignalClient.Listen(target, identity, ice, certificate.RawData, consent, ct)
                .ConfigureAwait(false);
            await ServeStreams(quic, local, binding, ct).ConfigureAwait(false);
        }
    }

    internal static async Task ServeStreams(WindowsQuicDatagrams quic, IPEndPoint local, GuestBinding binding, CancellationToken ct)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        session.CancelAfter(TimeSpan.FromSeconds(10));
        await quic.WaitForBudget(session.Token).ConfigureAwait(false);
        quic.EnableReliableStreams();
        var children = new List<Task>();
        try
        {
            while (!session.IsCancellationRequested)
            {
                var stream = await quic.AcceptReliableStream(session.Token).ConfigureAwait(false);
                children.RemoveAll(t => t.IsCompletedSuccessfully);
                if (children.Count >= 12) { stream.Dispose(); break; }
                bool first = children.Count == 0;
                children.Add(Bridge(stream, first));
            }
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(children).ConfigureAwait(false);
        }

        async Task Bridge(Stream remote, bool first)
        {
            using var stream = remote;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            try
            {
                lifetime.CancelAfter(TimeSpan.FromSeconds(8));
                var token = lifetime.Token;
                byte[] marker = new byte[1];
                await stream.ReadExactlyAsync(marker, token).ConfigureAwait(false);
                var kind = (SessionStreamKind)marker[0];
                if (!Enum.IsDefined(kind) || first != (kind == SessionStreamKind.Control))
                    throw new InvalidDataException("Unexpected guest stream");
                byte[] nonce = RandomNumberGenerator.GetBytes(32);
                await stream.WriteAsync(nonce, token).ConfigureAwait(false);
                var proof = new byte[64];
                await stream.ReadExactlyAsync(proof, token).ConfigureAwait(false);
                GuestSignal.Verify(binding.ViewerKey, GuestDirectTransport.StreamDigest(binding, kind, nonce), proof);
                using var tcp = new TcpClient(local.AddressFamily) { NoDelay = true };
                await tcp.ConnectAsync(local, token).ConfigureAwait(false);
                if (first) session.CancelAfter(Timeout.InfiniteTimeSpan);
                lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                var localStream = tcp.GetStream();
                var incoming = stream.CopyToAsync(localStream, token);
                var outgoing = localStream.CopyToAsync(stream, token);
                await Task.WhenAny(incoming, outgoing).ConfigureAwait(false);
                await lifetime.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(incoming, outgoing).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or
                InvalidDataException or CryptographicException) { }
            finally { if (first) await session.CancelAsync().ConfigureAwait(false); }
        }
    }
}
