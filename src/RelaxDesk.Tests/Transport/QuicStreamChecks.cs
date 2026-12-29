using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Session;

namespace RelaxDesk.Tests.Transport;

internal static class QuicStreamChecks
{
    public static async Task Run()
    {
        await NativeQuicWaitChecks.Run();
        CheckVideoCredit();
        var route = new DefaultNetworkChange(null);
        if (route.Observe(41, true) || route.Observe(41, true) ||
            route.Observe(42, false) || !route.Observe(43, true) || route.Observe(43, true) ||
            route.Lose(42, true) || !route.Lose(43, true) || route.Lose(43, true) ||
            route.Observe(44, false) || route.Lose(44, false) || !route.Observe(45, true) || !route.Observe(46, true) ||
            !DefaultNetworkChange.CanRetry(new OperationCanceledException(), true, true) ||
            DefaultNetworkChange.CanRetry(new OperationCanceledException(), true, false) ||
            DefaultNetworkChange.CanRetry(new AuthenticationException(), true, true) ||
            DefaultNetworkChange.CanRetry(new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer), true, true))
            throw new IOException("Default-route change did not preserve approved pin or terminal Host decisions");
        var changed = ConnectionRecovery.EvaluateTransportFailure(new OperationCanceledException(), true, true, false,
            routeChanged: true, usesRelay: true);
        var busy = ConnectionRecovery.EvaluateTransportFailure(new HostAdmissionException("admission-busy-v5"), true, false,
            changed.RecoveringNetwork);
        var ended = ConnectionRecovery.EvaluateTransportFailure(new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer),
            true, true, true, routeChanged: true, usesRelay: true);
        var unapproved = ConnectionRecovery.EvaluateTransportFailure(new IOException(), false, true, false,
            routeChanged: true, usesRelay: true);
        if (changed != new TransportRecovery(true, true, true) || busy != new TransportRecovery(true, false, true) ||
            ended.Retry || ended.ForceTcp || unapproved != default)
            throw new IOException("Client transport recovery did not preserve TCP fallback, admission or explicit Host termination");
        Console.WriteLine("PASS simulated default-network change requests bounded recovery only after approval");
        if (route.ObserveLink(46, ["192.0.2.2/24", "2001:db8::2/64"], true) ||
            route.ObserveLink(45, ["192.0.2.3/24"], true) ||
            route.ObserveLink(46, ["2001:db8::2/64", "192.0.2.2/24"], true) ||
            route.ObserveLink(46, ["192.0.2.3/24"], false) ||
            route.ObserveLink(46, ["192.0.2.3/24"], true) ||
            !route.ObserveLink(46, ["192.0.2.3/25", "default:0.0.0.0/0:192.0.2.1"], true) ||
            !route.ObserveLink(46, ["192.0.2.3/25", "default:0.0.0.0/0:192.0.2.2"], true) ||
            !route.Observe(47, true) ||
            route.ObserveLink(47, ["192.0.2.4/24"], true))
            throw new IOException("Link address changes did not respect the current route and first-frame state");
        Console.WriteLine("PASS address changes on the existing network only notify an active session");
        await CheckRelayRecoveryErrors();
        if (OperatingSystem.IsWindows() && QuicListener.IsSupported)
            await ProbeStreams();
    }

    private static void CheckVideoCredit()
    {
        const int ceiling = 20_000_000;
        var policy = new QuicBitrateController();
        policy.Observe(new QuicSendStatistics(100, 0), 10_000);
        int clean = policy.RecommendedVideoSendLimit(ceiling, 10_000);
        policy.Observe(new QuicSendStatistics(200, 0), 400_000);
        int delayed = policy.RecommendedVideoSendLimit(ceiling, 400_000);
        if (delayed >= clean || delayed < 32 || clean >= 248 || policy.Target(ceiling) != ceiling)
            throw new IOException("A delayed ACK window increased video backlog or reduced encoder bitrate");
        for (ulong i = 1; i <= 3; i++)
        {
            policy.Observe(new QuicSendStatistics(200 + 100 * i, 0), 10_000);
            if (policy.RecommendedVideoSendLimit(ceiling, 10_000) != (i < 3 ? delayed : clean))
                throw new IOException("Video send credit reopened without three clean windows");
        }

        if (QuicBitrateController.CreditWaitMilliseconds(null) != 180 ||
            QuicBitrateController.CreditWaitMilliseconds(new(5_000, 1_000, 0, 0, 0)) != 180 ||
            QuicBitrateController.CreditWaitMilliseconds(new(220_000, 20_000, 0, 0, 0)) != 300 ||
            QuicBitrateController.CreditWaitMilliseconds(new(uint.MaxValue, uint.MaxValue, 0, 0, 0)) != 450)
            throw new IOException("Video send credit deadline not bounded for RTT and jitter");
        Span<byte> fragment = stackalloc byte[21];
        fragment.Clear();
        "RDF1"u8.CopyTo(fragment);
        BinaryPrimitives.WriteInt32LittleEndian(fragment[12..], 503452);
        if (DatagramVideoChannel.PartialFrameGrace(fragment) != TimeSpan.Zero)
            throw new IOException("First fragment incorrectly extended path detection");
        BinaryPrimitives.WriteInt32LittleEndian(fragment[16..], 32);
        if (DatagramVideoChannel.PartialFrameGrace(fragment) != TimeSpan.FromMilliseconds(350) ||
            DatagramVideoChannel.PartialFrameGrace(fragment[..12]) != TimeSpan.Zero)
            throw new IOException("Partial frame credit deadline diverged from assembly window");
        BinaryPrimitives.WriteInt32LittleEndian(fragment[12..], 65535);
        if (DatagramVideoChannel.PartialFrameGrace(fragment) != TimeSpan.Zero)
            throw new IOException("Short frame incorrectly extended path detection");
        Console.WriteLine($"PASS QUIC credit clean={clean} delayed={delayed}, bounded stall detection and recovery");
    }

    private sealed class RelayErrorHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(response());
        }
    }

    private static async Task CheckRelayRecoveryErrors()
    {
        var route = new DeviceRelayTarget(new(new Uri("https://localhost"), Guid.NewGuid()), "123456789", new string('A', 64));
        async Task Check(Func<HttpResponseMessage> response, bool retry, HttpStatusCode? upgradeStatus = null)
        {
            using var upgrade = upgradeStatus is { } status
                ? new HttpMessageInvoker(new RelayErrorHandler(() => new HttpResponseMessage(status))) : null;
            using var transport = new DeviceRelayTransport(route, new RelayErrorHandler(response), upgrade);
            try
            {
                await transport.OpenAsync(route.DeviceId, 48200, SessionStreamKind.Control, CancellationToken.None);
                throw new InvalidOperationException("Relay error unexpectedly opened a stream");
            }
            catch (Exception error) when (error is IOException or AuthenticationException)
            {
                var recovery = ConnectionRecovery.EvaluateTransportFailure(error, true, false, true, usesRelay: true);
                if (recovery.Retry != retry || (error is AuthenticationException) == retry)
                    throw new IOException("Relay error was classified incorrectly for recovery", error);
            }
        }
        await Check(() => new HttpResponseMessage(HttpStatusCode.NotFound), true);
        await Check(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), true);
        await Check(() => new HttpResponseMessage(HttpStatusCode.Unauthorized), false);
        await Check(() => new HttpResponseMessage(HttpStatusCode.Forbidden), false);
        await Check(() => throw new HttpRequestException(HttpRequestError.SecureConnectionError), false);
        HttpResponseMessage Created() => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new DeviceRelaySession(new string('A', 64)))
        };
        await Check(Created, false, HttpStatusCode.Unauthorized);
        await Check(Created, false, HttpStatusCode.Forbidden);
        await Check(Created, true, HttpStatusCode.ServiceUnavailable);
        Console.WriteLine("PASS Relay recovery retries network unavailability and stops on authentication failure");
    }

    [SupportedOSPlatform("windows")]
    private static async Task ProbeStreams()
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
            var audioTicket = new SessionTicket(expires);
            var claims = new QuicStreamClaims(new Dictionary<SessionStreamKind, SessionTicket>
            {
                [SessionStreamKind.Control] = controlTicket,
                [SessionStreamKind.File] = fileTicket,
                [SessionStreamKind.Audio] = audioTicket
            });
            await Reject(viewer, host, claims, SessionStreamKind.Control, fileTicket);
            var control = await Open(viewer, host, claims, SessionStreamKind.Control, controlTicket);
            await using var viewerControl = control.Viewer;
            await using var hostControl = control.Host;
            await Reject(viewer, host, claims, SessionStreamKind.Control, controlTicket);
            var router = new AttachmentRouter();
            var innerTicket = new SessionTicket(expires);
            using var attachment = router.Register("data-v2", innerTicket);
            var audio = await Open(viewer, host, claims, SessionStreamKind.Audio, audioTicket);
            Task<bool> wrongRoute = router.RouteStream(audio.Host, "audio-v2", certificate, ct);
            await using (var wrongFile = await Authenticate(audio.Viewer))
            {
                await Wire.Write(wrongFile, new("data-v2", Text: innerTicket.Value), ct);
                if (await wrongRoute) throw new IOException("An audio carrier consumed the file slot");
            }
            var file = await Open(viewer, host, claims, SessionStreamKind.File, fileTicket);
            Task<bool> routing = router.RouteStream(file.Host, "data-v2", certificate, ct);
            await using var viewerFile = await Authenticate(file.Viewer);

            async Task<SslStream> Authenticate(QuicStream stream)
            {
                var tls = new SslStream(stream);
                try
                {
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "RelaxDesk",
                        RemoteCertificateValidationCallback = (_, peer, _, _) => peer is not null &&
                            CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), pin)
                    }, ct);
                    return tls;
                }
                catch { await tls.DisposeAsync(); throw; }
            }
            await Wire.Write(viewerFile, new("data-v2", Text: innerTicket.Value), ct);
            if (!await routing) throw new IOException("Host rejected the authenticated file carrier");
            var hostFile = (await attachment.Read(ct)).Stream;
            Task upload = Upload();
            if (await Task.WhenAny(upload, Task.Delay(150, ct)) == upload)
                throw new IOException("QUIC file stream was not backpressured");
            await Ping(viewerControl, hostControl);
            byte[] chunk = new byte[64 * 1024];
            for (int i = 0; i < 256; i++) await hostFile.ReadExactlyAsync(chunk, ct);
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
