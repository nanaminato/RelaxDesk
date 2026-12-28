using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Session;

namespace RelaxDesk.Tests.Connection;

internal static class SessionAdmissionChecks
{
    private sealed class Clock : TimeProvider
    {
        public long Tick;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Tick;
    }

    public static async Task<int> Run()
    {
        int checks = 0;
        void Check(bool result, string description)
        {
            if (!result) throw new InvalidOperationException("Session admission: " + description);
            checks++;
        }

        var clock = new Clock();
        var limits = new AdmissionRateLimits(clock);
        Check(AdmissionRateLimits.AddressKey(IPAddress.Parse("::ffff:192.0.2.1")) == "192.0.2.1", "mapped IPv4");
        Check(AdmissionRateLimits.AddressKey(IPAddress.Parse("2001:db8::1")) ==
              AdmissionRateLimits.AddressKey(IPAddress.Parse("2001:db8::999")), "IPv6 prefix");
        var attempts = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ =>
            Task.Run(() => limits.Take("password", "same-device", 6))));
        Check(attempts.Count(x => x) == 6, "concurrent password budget");
        clock.Tick += TimeSpan.FromSeconds(59).Ticks;
        Check(!limits.Take("password", "same-device", 6), "does not reset early");
        clock.Tick += TimeSpan.FromSeconds(1).Ticks;
        Check(limits.Take("password", "same-device", 6), "recovers after window");
        limits.PasswordFailed("ip:fixture");
        limits.PasswordFailed("ip:fixture");
        Check(limits.CanVerifyPassword("ip:fixture"), "first two failures stay quick");
        limits.PasswordFailed("ip:fixture");
        Check(!limits.CanVerifyPassword("ip:fixture") && limits.CanVerifyPassword("ip:other"), "cooldown isolated by key");
        clock.Tick += TimeSpan.FromSeconds(2).Ticks;
        Check(limits.CanVerifyPassword("ip:fixture"), "third failure cools for two seconds");
        limits.PasswordFailed("ip:fixture");
        clock.Tick += TimeSpan.FromSeconds(3).Ticks;
        Check(!limits.CanVerifyPassword("ip:fixture"), "repeated failures increase cooldown");
        limits.ClearPasswordFailures("ip:fixture");
        Check(limits.CanVerifyPassword("ip:fixture"), "verified device streak can clear");
        var flood = new AdmissionRateLimits(clock);
        Check(Enumerable.Range(0, 2048).All(n => flood.Take("issue", n.ToString(), 1)), "bounded book fills");
        Check(!flood.Take("issue", "new", 1) && !flood.Take("issue", "0", 1), "no eviction of unexpired entries");
        clock.Tick += TimeSpan.FromMinutes(1).Ticks;
        Check(flood.Take("issue", "new", 1), "expired keys reclaimed");

        using var certificate = SessionCertificate.Create();
        using var wrong = SessionCertificate.Create();
        string device = new('A', 64);
        var now = DateTimeOffset.UtcNow;
        var credential = DeviceAdmissionCredential.Issue(certificate, device, now);
        Check(DeviceAdmissionCredential.Verify(certificate, device, credential, now), "signed credential accepted");
        Check(!DeviceAdmissionCredential.Verify(wrong, device, credential, now), "other host fails");
        Check(!DeviceAdmissionCredential.Verify(certificate, new('B', 64), credential, now), "other device fails");
        Check(!DeviceAdmissionCredential.Verify(certificate, device, credential, now.AddDays(30)), "expired credential fails");
        Check(!DeviceAdmissionCredential.Verify(certificate, device, credential[..^2] + "!!", now), "malformed credential fails");

        var sessions = new SingleSessionAdmission();
        var a = sessions.Begin(device)!;
        Check(sessions.Begin() is null && sessions.ReadReady() is null, "first approval is exclusive");
        sessions.MarkReady(a);
        Check(sessions.ReadReady() == a && !a.Replacement.IsCancellationRequested, "observation/cancel leaves first session active");
        var reconnectCompletion = sessions.ReadReconnectCompletion(device);
        Check(reconnectCompletion is { IsCompleted: false } && reconnectCompletion == a.Completion &&
              sessions.ReadReconnectCompletion(new('B', 64)) is null && !a.Replacement.IsCancellationRequested,
            "only the same device can observe cleanup without triggering replacement");
        string successorDevice = new('B', 64);
        Check(!sessions.IsSupersededReconnect(device), "same viewer may wait for cleanup");
        var contenders = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => sessions.ReserveReplacement(a, successorDevice))));
        var b = contenders.Single(x => x is not null)!;
        Check(a.Replacement.IsCancellationRequested && sessions.ReadReady() is null, "one reservation signals replacement");
        Check(sessions.ReadReconnectCompletion(device) is null, "reconnect cannot wait on a session already reserved for takeover");
        Check(sessions.IsSupersededReconnect(device) && !sessions.IsSupersededReconnect(successorDevice),
            "a confirmed takeover terminates old viewer retries");
        Check(!sessions.Promote(b) && sessions.Begin() is null, "no grant before old cleanup");
        sessions.End(a);
        await a.Completion;
        Check(reconnectCompletion?.IsCompletedSuccessfully == true, "reconnect waiter is released by ordinary cleanup");
        Check(sessions.Promote(b), "cleanup releases exactly the reserved successor");
        sessions.MarkReady(b);
        Check(sessions.IsSupersededReconnect(device) && !sessions.IsSupersededReconnect(successorDevice),
            "old viewer remains stale after takeover");
        Check(sessions.ReserveReplacement(a) is null && !b.Replacement.IsCancellationRequested, "stale consent cannot replace later session");
        var c = sessions.ReserveReplacement(b)!;
        sessions.End(b, clean: false);
        Check(!sessions.Promote(c), "failed cleanup cannot transfer ownership");
        Check(!ConnectionRecovery.IsTransient(new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer)), "no automatic reacquisition");
        Check(ConnectionRecovery.IsExplicitEnd(new("session-ended-v2", Text: "host-ended", EndReason: SessionEndReason.ReplacedByViewer)), "replacement reason on wire");

        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var socket = await listener.AcceptTcpClientAsync();
            using var stream = new SslStream(socket.GetStream(), false);
            var router = new AttachmentRouter();
            var v4 = new IPEndPoint(IPAddress.Parse("192.0.2.7").MapToIPv6(), 7000);
            var v6 = new IPEndPoint(IPAddress.Parse("64:ff9b::c000:207"), 7000);
            var only4 = AddressFamilyPreference.IPv4Only;
            var only6 = AddressFamilyPreference.IPv6Only;
            Check(AttachmentRouter.AllowsPeer(only4, v4, null) && !AttachmentRouter.AllowsPeer(only6, v4, null),
                "mapped inbound peer counts as IPv4");
            Check(AttachmentRouter.AllowsPeer(only6, v6, null) && !AttachmentRouter.AllowsPeer(only4, v6, null),
                "classify synthesized IPv6 by the local socket");
            Check(!AttachmentRouter.AllowsPeer(only6, null, v6) && AttachmentRouter.AllowsPeer(only6, v4,
                new IPEndPoint(v4.Address.MapToIPv4(), 1234)), "unknown peer rejected, same-machine bridge allowed");
            var strictTicket = new SessionTicket(now.AddMinutes(1));
            using (var strict = router.ForSession(only6).Register("media-v2", strictTicket))
            {
                var media = new Packet("media-v2", Text: strictTicket.Value);
                Check(!router.Route(new(null, stream, media)) && !strict.Connection.Task.IsCompleted,
                    "unverified attachment cannot consume a strict slot");
                Check(router.Route(new(socket, stream, media)), "local IPv4 Relay may carry an IPv6-only session");
                strict.Detach();
            }
            var ticket = new SessionTicket(now.AddMinutes(1));
            using var slot = router.Register("media-v2", ticket);
            Check(!router.Route(new(socket, stream, new(FullControlProtocol.PasswordRequest, Text: ticket.Value))), "login cannot consume media slot");
            Check(!router.Route(new(socket, stream, new("data-v2", Text: ticket.Value))), "wrong kind cannot consume slot");
            Check(!router.Route(new(socket, stream, new("media-v2", Text: new string('0', 64)))), "wrong ticket cannot consume slot");
            var binding = new IncomingConnection(socket, stream, new("media-v2", Text: ticket.Value));
            Check(router.Route(binding) && await slot.Read(CancellationToken.None) == binding && !router.Route(binding),
                "matching attachment routed exactly once");

            var standbyTicket = new SessionTicket(now.AddMinutes(1));
            var standbyBinding = new IncomingConnection(socket, stream, new(TcpVideoFallbackProtocol.Bind, Text: standbyTicket.Value));
            var socketHandle = socket.Client.SafeHandle;
            using (var standbySlot = router.Register(TcpVideoFallbackProtocol.Bind, standbyTicket))
            {
                Check(AttachmentRouter.IsAttachment(standbyBinding.First) && router.Route(standbyBinding) &&
                      await standbySlot.Read(CancellationToken.None) == standbyBinding, "standby video routed to its one-use slot");
                standbySlot.Detach();
            }
            Check(!socketHandle.IsClosed && !router.Route(standbyBinding), "detached standby remains live and its slot cannot be replayed");
        }

        foreach (string mode in new[] { "confirm", "cancel", "reconnect", "rdp-confirm", "rdp-cancel", "rdp-reconnect", "wrong-password", "rate-limit", "locked-console",
                     "locked-console-unsupported", "locked-console-active", "totp-confirm", "totp-reject", "totp-cancel", "totp-reconnect" })
        {
            bool direct = mode.StartsWith("rdp-", StringComparison.Ordinal);
            bool reconnecting = mode is "reconnect" or "rdp-reconnect" or "totp-reconnect";
            bool totp = mode.StartsWith("totp-", StringComparison.Ordinal);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = deadline.Token;
            string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            string offer = new('C', 64);
            var server = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync(ct);
                using var ssl = new SslStream(socket.GetStream());
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
                var hello = await Wire.Read(ssl, ct, 16 * 1024);
                if (hello.Kind != FullControlProtocol.PasswordRequest || hello.DeviceCredential != credential ||
                    hello.ReconnectOnly != reconnecting || hello.RdpTakeover != (direct && !reconnecting))
                    throw new IOException("Wrong test login shape");
                if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data);
                var challenge = RandomNumberGenerator.GetBytes(32);
                await Wire.Write(ssl, new(FullControlProtocol.DeviceChallenge, Data: challenge), ct);
                var proof = await Wire.Read(ssl, ct, 2048);
                using var publicKey = DeviceIdentity.Import(hello.DeviceKey!);
                if (!DeviceIdentity.Verify(publicKey, challenge, pin, proof.Data!)) throw new IOException("Incorrect device proof");
                if (totp)
                {
                    var request = TotpExchange.CreateChallenge();
                    await Wire.Write(ssl, request, ct);
                    if (reconnecting) return;
                    var response = TotpExchange.ReadResponse(
                        await Wire.Read(ssl, ct, TotpExchange.MaximumPacketBytes), request.Data!);
                    if (mode == "totp-cancel")
                    {
                        if (response is not null) throw new IOException("Expected TOTP cancellation only");
                        return;
                    }
                    if (response != new TotpAnswer("287082", true)) throw new IOException("Unexpected TOTP proof");
                    await Wire.Write(ssl, new(mode == "totp-reject" ? TotpExchange.Rejected : TotpExchange.Accepted), ct);
                    if (mode == "totp-confirm")
                        await Wire.Write(ssl, new("admission-desktop-unavailable-v5"), ct);
                    return;
                }
                switch (mode)
                {
                    case "locked-console" or "locked-console-unsupported" or "locked-console-active":
                    {
                        var lockedChallenge = RandomNumberGenerator.GetBytes(32);
                        await Wire.Write(ssl, new(FullControlProtocol.LockedConsoleChallenge, Data: lockedChallenge), ct);
                        var lockedProof = await Wire.Read(ssl, ct, 2048);
                        if (lockedProof != new Packet(FullControlProtocol.LockedConsoleProof, Data: lockedProof.Data) ||
                            lockedProof.Data is not { Length: 64 } signature ||
                            !DeviceIdentity.VerifyLockedConsole(publicKey, lockedChallenge, pin, signature) ||
                            DeviceIdentity.Verify(publicKey, lockedChallenge, pin, signature))
                            throw new IOException("Incorrect locked console proof or signature scope");
                        if (mode != "locked-console-active")
                        {
                            await Wire.Write(ssl, new(mode == "locked-console" ? "admission-desktop-unavailable-v5" :
                                FullControlProtocol.LockedConsoleUnsupported), ct);
                            return;
                        }
                        string ticket = new('D', 64);
                        var topology = new DisplaySessionInfo(
                            [new("one", new(0,0,2,2), 0,96,96,true,false,new string('A',64))], ["one","all"], "one", 1);
                        await Wire.Write(ssl, new(FullControlProtocol.Approved, Text: ticket, Capabilities: ["deflate"],
                            InputVersion: InputProtocol.Version, DisplayVersion: DisplayProtocol.TopologyVersion, DisplayState: topology,
                            VideoVersion: VideoSettingsProtocol.Version, VideoSettings: VideoSettingsProtocol.Default,
                            LockedConsoleSas: true), ct);
                        using var mediaSocket = await listener.AcceptTcpClientAsync(ct);
                        using var media = new SslStream(mediaSocket.GetStream());
                        await media.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
                        if (await Wire.Read(media, ct, 2048) != new Packet("media-v2", Text: ticket))
                            throw new IOException("Locked console media binding missing");
                        await Wire.Write(media, new("media-approved-v2"), ct);
                        await RunLockedConsoleHost(ssl, media, topology, ct);
                        return;
                    }
                    case "wrong-password" or "rate-limit":
                        await Wire.Write(ssl, new(mode == "wrong-password" ? FullControlProtocol.PasswordRejected : "admission-rate-limited-v5"), ct);
                        return;
                }

                await Wire.Write(ssl, new(direct ? "rdp-takeover-offer-v1" : "takeover-offer-v5", Text: offer), ct);
                if (reconnecting) return;
                var reply = await Wire.Read(ssl, ct, 2048);
                if (mode is "cancel" or "rdp-cancel")
                {
                    if (reply != new Packet("takeover-cancel-v5")) throw new IOException("Expected cancellation only");
                    return;
                }
                if (reply != new Packet("takeover-confirm-v5", Text: offer)) throw new IOException("Wrong confirmation binding");
                if (direct)
                {
                    var brokerChallenge = RandomNumberGenerator.GetBytes(32);
                    await Wire.Write(ssl, new(FullControlProtocol.LockedConsoleChallenge, Data: brokerChallenge), ct);
                    var brokerProof = await Wire.Read(ssl, ct, 2048);
                    if (brokerProof != new Packet(FullControlProtocol.LockedConsoleProof, Data: brokerProof.Data) ||
                        brokerProof.Data is not { Length: 64 } signature ||
                        !DeviceIdentity.VerifyLockedConsole(publicKey, brokerChallenge, pin, signature))
                        throw new IOException("Explicit RDP takeover must return the broker-bound device proof");
                    await Wire.Write(ssl, new("admission-rdp-takeover-failed-v1"), ct);
                    return;
                }
                await Wire.Write(ssl, new("admission-stale-v5"), ct);
            }, ct);
            int prompted = 0;
            using var viewer = new SessionClient
            {
                OpenDeviceKey = () => ECDsa.Create(ECCurve.NamedCurves.nistP256),
                RequestTotp = _ =>
                {
                    prompted++;
                    return Task.FromResult<TotpAnswer?>(mode == "totp-cancel" ? null : new("287082", true));
                }
            };
            try
            {
                await viewer.ConnectWithPassword("localhost", ((IPEndPoint)listener.LocalEndpoint).Port, pin,
                    "tester", "fixture-password", (_, _) => Task.FromResult(false), ct, reconnectOnly: reconnecting,
                    deviceCredential: credential, confirmTakeover: _ => { prompted++; return Task.FromResult(mode == "confirm"); },
                    confirmRdpTakeover: direct ? _ => { prompted++; return Task.FromResult(mode == "rdp-confirm"); } : null);
                if (mode != "locked-console-active") throw new IOException("Fixture must not authorize a desktop");
                Check(viewer.Features.Length == 0 && viewer.Data is null && viewer.ClipboardData is null &&
                      viewer.AudioData is null && viewer.Media is not null && viewer.SupportsLockedConsoleSas,
                    "locked console opens only the authorized media channel and negotiates SAS");
                Check(await RunLockedConsoleViewer(viewer, ct), "same locked console TLS session carries new desktop and input after unlock");
            }
            catch (HostAdmissionException error) when (totp)
            {
                string expected = mode switch
                {
                    "totp-confirm" => "admission-desktop-unavailable-v5",
                    "totp-cancel" => TotpExchange.Cancelled,
                    _ => TotpExchange.Rejected
                };
                Check(error.Reason == expected, "TOTP only authorizes the next admission state");
            }
            catch (HostAdmissionException error) when (mode is "confirm" or "cancel" or "rate-limit")
            {
                Check(error.Reason == (mode == "confirm" ? "admission-stale-v5" : mode == "cancel" ?
                    "takeover-cancel-v5" : "admission-rate-limited-v5"), "distinct negotiation status");
            }
            catch (InvalidDataException) when (reconnecting) { Check(true, "automatic reconnect refuses any offer"); }
            catch (HostAdmissionException error) when (direct && !reconnecting)
            {
                Check(error.Reason == (mode == "rdp-cancel" ? "takeover-cancel-v5" : "admission-rdp-takeover-failed-v1") &&
                      !ConnectionRecovery.CanRetryDesktop(error, true), "direct takeover failure or cancellation is terminal");
            }
            catch (HostAdmissionException error) when (mode == "locked-console")
            { Check(error.Reason == "admission-desktop-unavailable-v5", "locked console proof alone does not approve a session"); }
            catch (HostAdmissionException error) when (mode == "locked-console-unsupported")
            { Check(error.Reason == FullControlProtocol.LockedConsoleUnsupported, "platform refusal is a distinct admission status"); }
            catch (PasswordLoginRejectedException) when (mode == "wrong-password") { Check(true, "password denial accepted after device proof"); }
            await server;
            Check(prompted == (mode is "confirm" or "cancel" or "rdp-confirm" or "rdp-cancel" or
                "totp-confirm" or "totp-reject" or "totp-cancel" ? 1 : 0), "only manual valid offers prompt");
        }
        return checks;
    }

    private static async Task RunLockedConsoleHost(Stream control, Stream media, DisplaySessionInfo topology, CancellationToken ct)
    {
        var display = new DisplaySwitchSession(topology, true);
        var channel = new TcpTlsVideoChannel(media, true, true);
        var epoch = new ServiceDesktopEpoch();
        epoch.Observe(ServiceInputDesktop.LockedConsole);
        long sequence = 0;
        int accepted = 0;
        void Require(bool condition)
        {
            if (!condition) throw new IOException("Unexpected display or input during locked console TLS handoff");
        }
        async Task ReadControl(string kind, long generation)
        {
            var packet = await SessionControl.Read(control, ct);
            Require(packet.Kind == kind && packet.Sequence == ++sequence && packet.DisplayGeneration == generation);
        }
        async Task ReadInput(long generation, bool authorized)
        {
            var packet = await SessionControl.Read(control, ct);
            Require(packet == InputProtocol.Encode(new("move"), ++sequence, generation));
            Require(display.TryInput(packet.DisplayGeneration, () =>
            {
                Require(epoch.Accept(generation));
                accepted++;
            }) == authorized);
        }
        await ReadInput(1, false);
        await channel.Write(Frame(1, 0x52), ct);
        await ReadControl("display-ready-v2", 1);
        Require(display.Confirm(1));
        await ReadInput(1, true);

        display.SuspendTopology(() => {});
        epoch.Observe(ServiceInputDesktop.UserDesktop);
        var next = display.ApplyTopology(topology with { Generation = 2 }, () => {});
        await Wire.Write(control, new("display-topology-v2", DisplayState: next), ct);
        await ReadInput(1, false);
        await ReadControl("display-configured-v2", 2);
        Require(display.ConfirmConfiguration(2));
        await ReadInput(2, false);
        await channel.Write(Frame(2, 0xA4), ct);
        await ReadControl("display-ready-v2", 2);
        Require(display.Confirm(2));
        await ReadInput(1, false);
        await ReadInput(2, true);
        Require(accepted == 2);
        await Wire.Write(control, new("pong-v2", 99), ct);

        static MediaFrame Frame(long generation, byte color)
        {
            using var bytes = new MemoryStream();
            using (var compressed = new DeflateStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
                compressed.Write(Enumerable.Repeat(color, 16).ToArray());
            return new(MediaCodec.DeflateBgra, generation, 0, 2, 2, true, false, 0, 0, [], bytes.ToArray(), generation, 1);
        }
    }

    private static async Task<bool> RunLockedConsoleViewer(SessionClient client, CancellationToken ct)
    {
        var display = new DisplayViewerSession(client.DisplayState!, true);
        long sequence = 0;
        Task Input(long generation) => Wire.Write(client.Control, InputProtocol.Encode(new("move"), ++sequence, generation), ct);
        Task Control(string kind, long generation) => Wire.Write(client.Control, new(kind, ++sequence, DisplayGeneration: generation), ct);

        await Input(1);
        var locked = await client.Video.Read(ct);
        if (!Presented(locked, 1, 0x52)) return false;
        await Control("display-ready-v2", 1);
        await Input(1);

        var update = await SessionControl.Read(client.Control, ct);
        if (update.Kind != "display-topology-v2" || update.DisplayState is null) return false;
        display.ReceiveTopology(update.DisplayState);
        if (display.Ready || display.AcceptFrame(locked)) return false;
        await Input(1);
        await Control("display-configured-v2", 2);
        await Input(2);
        if (!Presented(await client.Video.Read(ct), 2, 0xA4)) return false;
        await Control("display-ready-v2", 2);
        await Input(1);
        await Input(2);
        return await Wire.Read(client.Control, ct) == new Packet("pong-v2", 99);

        bool Presented(MediaFrame frame, long generation, byte color)
        {
            if (!frame.KeyFrame || frame.DisplayGeneration != generation || !display.AcceptFrame(frame)) return false;
            using var encoded = new MemoryStream(frame.Data);
            using var decoder = new DeflateStream(encoded, CompressionMode.Decompress);
            byte[] pixels = new byte[16];
            decoder.ReadExactly(pixels);
            return pixels.All(pixel => pixel == color) && decoder.ReadByte() == -1 && display.Presented(generation);
        }
    }
}
