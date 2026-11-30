using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core;

internal static class QuicStreamChecks
{
    public static async Task Run()
    {
        var route = new DefaultNetworkChange(null);
        if (route.Observe(41, true) || route.Observe(41, true) ||
            route.Observe(42, false) || !route.Observe(43, true) || route.Observe(43, true) ||
            !DefaultNetworkChange.CanRetry(new OperationCanceledException(), true, true) ||
            DefaultNetworkChange.CanRetry(new OperationCanceledException(), true, false) ||
            DefaultNetworkChange.CanRetry(new AuthenticationException(), true, true) ||
            DefaultNetworkChange.CanRetry(new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer), true, true))
            throw new IOException("Default-route change did not preserve approved pin or terminal Host decisions");
        Console.WriteLine("PASS simulated default-network change requests bounded recovery only after approval");
        if (OperatingSystem.IsWindows() && QuicListener.IsSupported)
            await ProbeStreams();
    }

    [SupportedOSPlatform("windows")]
    static async Task ProbeStreams()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var ct = deadline.Token;
        using var certificate = SessionCertificate.Create();
        byte[] pin = certificate.GetCertHash(HashAlgorithmName.SHA256);
        var alpn = new SslApplicationProtocol("relaxdesk-reliable-stream-probe");
        await using var listener = await QuicListener.ListenAsync(new()
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0), ApplicationProtocols = [alpn],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 1, DefaultStreamErrorCode = 1, MaxInboundBidirectionalStreams = 4,
                ServerAuthenticationOptions = new() { ApplicationProtocols = [alpn], ServerCertificate = certificate }
            })
        }, ct);

        async Task<(QuicConnection Viewer, QuicConnection Host)> Connect()
        {
            var pending = listener.AcceptConnectionAsync(ct);
            var viewer = await QuicConnection.ConnectAsync(new()
            {
                RemoteEndPoint = listener.LocalEndPoint, DefaultCloseErrorCode = 1, DefaultStreamErrorCode = 1,
                ClientAuthenticationOptions = new()
                {
                    TargetHost = "RelaxDesk", ApplicationProtocols = [alpn],
                    RemoteCertificateValidationCallback = (_, peer, _, _) => peer is not null &&
                        CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), pin)
                }
            }, ct);
            return (viewer, await pending);
        }

        async Task<(QuicStream Viewer, QuicStream Host)> Open(QuicConnection viewer, QuicConnection host,
            QuicStreamClaims claims, SessionStreamKind kind, SessionTicket ticket)
        {
            var incoming = host.AcceptInboundStreamAsync(ct);
            var outgoing = await viewer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);
            var binding = QuicStreamClaims.Bind(outgoing, kind, ticket.Value, ct);
            var accepted = await incoming;
            if (await claims.Accept(accepted, ct) != kind) throw new IOException("Unexpected QUIC probe channel tag");
            await binding;
            return (outgoing, accepted);
        }

        async Task Reject(QuicConnection viewer, QuicConnection host, QuicStreamClaims claims, SessionStreamKind kind, SessionTicket ticket)
        {
            var incoming = host.AcceptInboundStreamAsync(ct);
            await using var outgoing = await viewer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);
            var binding = QuicStreamClaims.Bind(outgoing, kind, ticket.Value, ct);
            await using var accepted = await incoming;
            try { await claims.Accept(accepted, ct); }
            catch (AuthenticationException)
            {
                accepted.Abort(QuicAbortDirection.Both, 1);
                try { await binding; }
                catch (QuicException) { return; }
            }
            throw new IOException("Wrong or replayed QUIC channel ticket was accepted");
        }

        async Task Ping(QuicStream viewer, QuicStream host)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(TimeSpan.FromSeconds(2));
            var token = bound.Token;
            var ping = new Packet("ping-v2", 1);
            await Wire.Write(viewer, ping, token);
            if (await Wire.Read(host, token) != ping) throw new IOException("QUIC control did not deliver ping");
            var pong = new Packet("pong-v2", 1);
            await Wire.Write(host, pong, token);
            if (await Wire.Read(viewer, token) != pong) throw new IOException("QUIC control did not deliver pong");
        }

        var original = await Connect();
        await using (var viewer = original.Viewer)
        await using (var host = original.Host)
        {
            var expires = DateTimeOffset.UtcNow.AddSeconds(15);
            var controlTicket = new SessionTicket(expires);
            var fileTicket = new SessionTicket(expires);
            var claims = new QuicStreamClaims(new Dictionary<SessionStreamKind, SessionTicket>
            {
                [SessionStreamKind.Control] = controlTicket,
                [SessionStreamKind.File] = fileTicket
            });
            await Reject(viewer, host, claims, SessionStreamKind.Control, fileTicket);
            var control = await Open(viewer, host, claims, SessionStreamKind.Control, controlTicket);
            await using var viewerControl = control.Viewer;
            await using var hostControl = control.Host;
            await Reject(viewer, host, claims, SessionStreamKind.Control, controlTicket);
            var file = await Open(viewer, host, claims, SessionStreamKind.File, fileTicket);
            await using var viewerFile = file.Viewer;
            await using var hostFile = file.Host;
            Task upload = Upload();
            if (await Task.WhenAny(upload, Task.Delay(150, ct)) == upload)
                throw new IOException("QUIC file stream was not backpressured");
            await Ping(viewerControl, hostControl);
            await hostFile.CopyToAsync(Stream.Null, ct);
            await upload;
            await viewer.CloseAsync(1, ct);
            try
            {
                if (await hostControl.ReadAsync(new byte[1], ct) != 0)
                    throw new IOException("Closed QUIC route still produced control data");
            }
            catch (QuicException) { }

            async Task Upload()
            {
                var payload = new byte[64 * 1024];
                for (int i = 0; i < 256; i++) await viewerFile.WriteAsync(payload, ct);
                viewerFile.CompleteWrites();
            }
        }

        var replacement = await Connect();
        await using var newViewer = replacement.Viewer;
        await using var newHost = replacement.Host;
        var replacementTicket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15));
        var replacementClaims = new QuicStreamClaims(new Dictionary<SessionStreamKind, SessionTicket>
            { [SessionStreamKind.Control] = replacementTicket });
        var newControl = await Open(newViewer, newHost, replacementClaims, SessionStreamKind.Control, replacementTicket);
        await using var newViewerControl = newControl.Viewer;
        await using var newHostControl = newControl.Host;
        await Ping(newViewerControl, newHostControl);
        Console.WriteLine("PASS real pinned QUIC stream probe: cross-channel/replayed tickets refused; control responds during a blocked 16 MiB file stream; replacement reconnects with the same pin");
    }
}
