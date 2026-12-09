using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

internal sealed record IceRelayFixture(Func<IIceVideoPath?> Open, Func<IPEndPoint, X509Certificate2, IQuicDatagrams> Connect,
    bool ExpectUdp, Action? CutUdp = null, bool RequestFile = false, bool ExpectQuicFile = false, bool RequestControl = false, bool ExpectQuicControl = false,
    bool BackgroundRecovery = false, bool TcpReconnect = false, Func<SessionClient, CancellationToken, Task>? ValidateRecovered = null,
    bool InterruptHostProbe = false, bool StartWithDirectTcp = false, bool StandbyUnavailable = false, bool DirectTcpSoak = false,
    bool SameSessionFileRecovery = false, bool SameSessionControlFallback = false, bool ControlIdleSoak = false,
    bool BackgroundIdleSoak = false, bool MoveControlToDirectTcp = false, string? WpfDirectControlViewer = null,
    bool DropDirectControlBinding = false, bool MeasureRelayControlBaseline = false, bool MeasureControlTraffic = false,
    bool ExpectLegacyControl = false, int SequentialDirectControlSessions = 0, string? SequentialCodec = null,
    bool DisableDirectControlMigration = false, bool DelayRelayControlFallback = false, bool CutControlStandbyFirst = false,
    bool WpfReconnectAfterControlLoss = false, bool WpfFileReattachWithDirectControl = false,
    bool DisableBackgroundIce = false, Func<long, IIceVideoPath?>? OpenRecoveryPath = null, bool WpfRejectApproval = false,
    bool FailQuicAfterNomination = false);

internal static class DeviceRelayChecks
{
    private sealed class CandidateClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }

    private sealed record HostResourceSample(double CpuMs, long WorkingSetBytes, long PrivateBytes, int Handles, int Threads);

    private sealed class RejectVideoUpgrade(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) =>
            request.RequestUri?.AbsolutePath == DeviceRelayProtocol.ViewerPath &&
            request.Headers.TryGetValues(DeviceRelayProtocol.ChannelHeader, out var channels) &&
            channels.Contains(nameof(SessionStreamKind.Video))
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : base.SendAsync(request, cancellation);
    }

    private sealed class OfflineDirectoryTransport : ISessionTransport
    {
        public ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation) =>
            ValueTask.FromException<SessionStream>(new IOException("The directory and Relay are unavailable"));
    }

    private sealed class DownloadSink(byte[] expected) : IIncomingTransferFile
    {
        private readonly MemoryStream _received = new(expected.Length);
        public Task Write(long offset, byte[] data, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (offset != _received.Length) throw new InvalidDataException("Download offset mismatch");
            _received.Write(data);
            return Task.CompletedTask;
        }

        public Task Commit(string expectedHash, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var bytes = _received.GetBuffer().AsSpan(0, checked((int)_received.Length));
            if (!bytes.SequenceEqual(expected) || Convert.ToHexString(SHA256.HashData(bytes)) != expectedHash)
                throw new InvalidDataException("QUIC download payload or hash changed");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => _received.DisposeAsync();
    }

    public static async Task RunContainer(string origin, string certificate, string? hostPath, TimeSpan? soakDuration = null)
    {
        using var cert = X509CertificateLoader.LoadCertificateFromFile(certificate);
        var server = new Uri(origin);
        if (server.Scheme != Uri.UriSchemeHttps || !IPAddress.TryParse(server.Host, out var address) || !IPAddress.IsLoopback(address))
            throw new ArgumentException("Container fixture requires loopback HTTPS");
        string? serverPin = null;
        SocketsHttpHandler Handler() => new()
        {
            AllowAutoRedirect = false, SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { cert } },
                RemoteCertificateValidationCallback = (_, leaf, _, errors) =>
                {
                    if (errors != SslPolicyErrors.None || leaf is null) return false;
                    string fingerprint = leaf.GetCertHashString(HashAlgorithmName.SHA256);
                    string expected = Interlocked.CompareExchange(ref serverPin, fingerprint, null) ?? fingerprint;
                    return expected == fingerprint;
                }
            }
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(60) + (soakDuration ?? TimeSpan.Zero));
        using var client = new HttpClient(Handler()) { BaseAddress = server };
        var identity = await client.GetFromJsonAsync<DeviceDirectoryServer>("/v1/directory", ct.Token)
                       ?? throw new IOException("Container directory unavailable");
        var folder = Directory.CreateTempSubdirectory("relaxdesk-relay-container-");
        try { await Run(new(server, identity.ServerId, serverPin ?? throw new IOException("Missing Relay TLS fingerprint")), Handler,
            hostPath, folder.FullName, ct.Token, soakDuration: soakDuration, relayOnly: true); }
        finally { folder.Delete(recursive: true); }
    }

    public static async Task Run(DeviceDirectorySettings settings, Func<SocketsHttpHandler> handler,
        string? hostPath, string folder, CancellationToken ct, IceRelayFixture? ice = null, bool verifyQuota = false,
        TimeSpan? soakDuration = null, bool relayOnly = false)
    {
        const string credentials = "a=ice-ufrag:Test\r\na=ice-pwd:0123456789abcdefghijkl\r\n";
        string? filtered = IceVideoProtocol.FilterDescription(credentials +
                                                              "a=candidate:a 1 UDP 100 192.168.1.24 48210 typ host\r\n" +
                                                              "a=candidate:b 1 UDP 90 stun.example 48210 typ host\r\n" +
                                                              "a=candidate:c 1 TCP 80 192.168.1.24 48211 typ host\r\n" +
                                                              "a=candidate:d 1 UDP 70 ::ffff:224.0.0.1 48212 typ host\r\n");
        if (filtered != credentials + "a=candidate:a 1 UDP 100 192.168.1.24 48210 typ host\r\na=end-of-candidates\r\n" ||
            IceVideoProtocol.FilterDescription(credentials + credentials) is not null)
            throw new IOException("ICE candidate or credentials validation failed");
        using var sockets = new HttpMessageInvoker(handler());
        using var wire = new HttpClient(handler()) { BaseAddress = settings.Origin };
        using var directory = new DeviceDirectoryClient(settings.Origin, settings.ServerId, handler());
        using var identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var streamKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string viewerKey = DeviceIdentity.Export(streamKey);
        long sequence = 0;
        using var certificate = SessionCertificate.Create();
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        if (await directory.AuthorizeRelayHost(identity, ct) is not null) throw new IOException("Unregistered key opened relay signaling");
        string deviceId = (await directory.Register(identity, fingerprint, ct))!.DeviceId;
        string hostToken = (await directory.AuthorizeRelayHost(identity, ct))!.RelayToken!;
        using var signal = await Open(DeviceRelayProtocol.HostSignalPath, hostToken);
        await Reject(DeviceRelayProtocol.HostSignalPath, hostToken);
        DeviceRelayOffer? missedOffer = null;
        if (verifyQuota)
        {
            var waiting = await CreateGroup(wire, settings, deviceId, viewerKey, ct);
            using var waitingSocket = await Open(DeviceRelayProtocol.ViewerPath, waiting, SessionStreamKind.Control);
            missedOffer = await ReceiveOffer();
            using var pairDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pairDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                if ((await waitingSocket.ReceiveAsync(new byte[1].AsMemory(), pairDeadline.Token)).MessageType != WebSocketMessageType.Close)
                    throw new IOException("Relay did not close an unpaired channel");
            }
            catch (WebSocketException) { }
        }
        Guid wrongServerId = Guid.NewGuid();
        using (var wrong = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath, new DeviceRelayRequest(wrongServerId, deviceId, viewerKey), ct))
        {
            if (wrong.StatusCode == HttpStatusCode.Forbidden)
            {
                var alias = new DeviceRelayTarget(settings, deviceId, fingerprint);
                var primary = new DeviceRelayTarget(settings with { ServerId = wrongServerId }, deviceId, fingerprint);
                using var transport = new DeviceRelayTransport(primary, [alias]);
                try
                {
                    using var stream = (await transport.OpenAsync(deviceId, 0, SessionStreamKind.Control, ct)).Stream;
                    throw new IOException("Relay transport accepted the wrong namespace");
                }
                catch (AuthenticationException error) when (error.InnerException is HttpRequestException { StatusCode: HttpStatusCode.Forbidden }) { }
                Console.WriteLine("PASS Relay namespace mismatch stops alias fallback");
            }
            else if (!relayOnly || wrong.StatusCode != HttpStatusCode.NotFound)
                throw new IOException($"Unexpected Relay namespace rejection: {wrong.StatusCode}");
        }
        if (verifyQuota)
        {
            using var response = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath, new DeviceRelayRequest(settings.ServerId, deviceId, viewerKey), ct);
            response.EnsureSuccessStatusCode();
            var reservation = (await response.Content.ReadFromJsonAsync<DeviceRelaySession>(ct))!;
            if (!reservation.CanCancel) throw new IOException("Local Relay did not advertise reservation cancellation");
            string proof = DeviceRelayProtocol.SignCancellation(streamKey, reservation.Token);
            if (await Cancel(DeviceRelayProtocol.SignCancellation(impostor, reservation.Token)) != HttpStatusCode.Unauthorized ||
                await Cancel(DeviceRelayProtocol.SignViewer(streamKey, reservation.Token, SessionStreamKind.Control, 1)) != HttpStatusCode.Unauthorized ||
                await Cancel(proof) != HttpStatusCode.NoContent ||
                await Cancel(proof) != HttpStatusCode.Unauthorized)
                throw new IOException("Relay cancellation did not enforce owner signature, operation binding and replay protection");
            await Reject(DeviceRelayProtocol.ViewerPath, reservation.Token, SessionStreamKind.Control);
            Console.WriteLine("PASS Relay reservation cancellation rejects wrong owners and replay");

            async Task<HttpStatusCode> Cancel(string proof)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, DeviceRelayProtocol.CancelPath);
                request.Headers.Add(DeviceRelayProtocol.TokenHeader, reservation.Token);
                request.Headers.Add(DeviceRelayProtocol.ProofHeader, proof);
                using var reply = await wire.SendAsync(request, ct);
                return reply.StatusCode;
            }
        }
        string group = await CreateGroup(wire, settings, deviceId, viewerKey, ct);
        await Reject(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.File);
        await Reject(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.Control, impostor);
        using var viewer = await Open(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.Control);
        var control = await ReceiveOffer();
        if (missedOffer is not null)
            await Reject(DeviceRelayProtocol.HostStreamPath, missedOffer.Ticket, missedOffer.Kind);
        await Reject(DeviceRelayProtocol.HostStreamPath, control.Ticket, SessionStreamKind.File);
        using var host = await Open(DeviceRelayProtocol.HostStreamPath, control.Ticket, control.Kind);
        await Reject(DeviceRelayProtocol.HostStreamPath, control.Ticket, control.Kind);
        await Reject(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.Control);
        using var endToEndViewer = new SslStream(new RelaySocketStream(viewer), false, (_, cert, _, _) =>
            cert?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
        using var endToEndHost = new SslStream(new RelaySocketStream(host));
        await Task.WhenAll(
            endToEndHost.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct),
            endToEndViewer.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, ct));
        byte[] payload = RandomNumberGenerator.GetBytes(96 * 1024);
        var loaded = new byte[payload.Length];
        await Task.WhenAll(endToEndViewer.WriteAsync(payload.AsMemory(), ct).AsTask(),
            endToEndHost.ReadExactlyAsync(loaded.AsMemory(), ct).AsTask());
        if (!payload.AsSpan().SequenceEqual(loaded)) throw new IOException("Relay changed inner TLS data");

        if (soakDuration is { } duration)
        {
            using var process = Process.GetCurrentProcess();
            var elapsed = Stopwatch.StartNew();
            TimeSpan nextSample = TimeSpan.Zero;
            TimeSpan nextHeartbeat = TimeSpan.FromSeconds(30);
            int waves = 0;
            long validatedPayloadBytes = 0;
            byte[] marker = [45];
            do
            {
                if (elapsed.Elapsed >= nextHeartbeat)
                {
                    var lease = await directory.Heartbeat(identity, ct);
                    if (lease?.DeviceId != deviceId) throw new IOException("Relay soak lost its Host directory lease");
                    nextHeartbeat = elapsed.Elapsed + TimeSpan.FromSeconds(30);
                }
                validatedPayloadBytes += await VerifyConcurrentGroups();
                // Read on both endpoints to service WebSocket keepalive and verify the original group survives churn.
                await endToEndViewer.WriteAsync(marker.AsMemory(), ct);
                await endToEndHost.ReadExactlyAsync(loaded.AsMemory(0, 1), ct);
                await endToEndHost.WriteAsync(loaded.AsMemory(0, 1), ct);
                await endToEndViewer.ReadExactlyAsync(loaded.AsMemory(0, 1), ct);
                if (loaded[0] != marker[0]) throw new IOException("Relay changed the soak control marker");
                waves++;
                if (elapsed.Elapsed >= nextSample)
                {
                    SampleProcess();
                    nextSample = elapsed.Elapsed + TimeSpan.FromSeconds(10);
                }
                if (elapsed.Elapsed < duration) await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            while (elapsed.Elapsed < duration);
            SampleProcess();
            Console.WriteLine($"PASS Relay soak completed {waves} concurrent connect, transfer and disconnect waves");
            Console.WriteLine($"Relay concurrent payload validated {validatedPayloadBytes:N0} bytes ({validatedPayloadBytes / elapsed.Elapsed.TotalSeconds / 1024:F1} KiB/s)");
            return;

            void SampleProcess()
            {
                process.Refresh();
                Console.WriteLine($"Relay soak t={elapsed.Elapsed.TotalSeconds:F1}s waves={waves} " +
                                  $"working_set_mib={process.WorkingSet64 / 1048576d:F1} private_mib={process.PrivateMemorySize64 / 1048576d:F1} " +
                                  $"handles={process.HandleCount} process_cpu_s={process.TotalProcessorTime.TotalSeconds:F2}");
            }
        }

        using (var audioViewer = await Open(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.AudioRecovery))
        {
            var offer = await ReceiveOffer();
            if (offer.Kind != SessionStreamKind.AudioRecovery)
                throw new IOException("Relay changed the audio recovery attachment kind");
            await Reject(DeviceRelayProtocol.HostStreamPath, offer.Ticket, SessionStreamKind.Audio);
            using var audioHost = await Open(DeviceRelayProtocol.HostStreamPath, offer.Ticket, offer.Kind);
            using var viewerStream = new SslStream(new RelaySocketStream(audioViewer), false, (_, cert, _, _) =>
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
            using var hostStream = new SslStream(new RelaySocketStream(audioHost));
            await Task.WhenAll(viewerStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, ct),
                hostStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct));
            var ticket = new SessionTicket(DateTimeOffset.UtcNow + AudioRecoveryProtocol.AttachTimeout);
            await Wire.Write(viewerStream, new(AudioRecoveryProtocol.BindKind, 1, Text: ticket.Value), ct);
            var bind = await Wire.Read(hostStream, ct);
            if (!AudioRecoveryProtocol.IsBinding(bind, 1) || !ticket.Consume(bind.Text, DateTimeOffset.UtcNow))
                throw new IOException("Relay audio recovery did not preserve the attachment binding");
            await Wire.Write(hostStream, new(AudioRecoveryProtocol.ApprovedKind, 1), ct);
            if (await Wire.Read(viewerStream, ct) != new Packet(AudioRecoveryProtocol.ApprovedKind, 1))
                throw new IOException("Relay audio recovery did not preserve the binding acknowledgement");
            await AudioProtocol.Write(hostStream, new AudioFrame(1, 0, true, [1, 0, 2, 0]), ct);
            if (!(await AudioProtocol.Read(viewerStream, ct)).Discontinuity)
                throw new IOException("Relay audio recovery lost the audio discontinuity marker");
            Console.WriteLine("PASS Relay audio recovery keeps a separate channel kind, pinned TLS and fresh audio binding");
        }

        using (var microphoneViewer = await Open(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.Microphone))
        {
            var microphone = await ReceiveOffer();
            if (microphone.Kind != SessionStreamKind.Microphone)
                throw new IOException("Relay changed the microphone attachment kind");
            await Reject(DeviceRelayProtocol.HostStreamPath, microphone.Ticket, SessionStreamKind.Audio);
            using var microphoneHost = await Open(DeviceRelayProtocol.HostStreamPath, microphone.Ticket, microphone.Kind);
            using var viewerStream = new SslStream(new RelaySocketStream(microphoneViewer), false, (_, cert, _, _) =>
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
            using var hostStream = new SslStream(new RelaySocketStream(microphoneHost));
            await Task.WhenAll(
                hostStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct),
                viewerStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, ct));
            var microphoneAdmission = new MicrophoneAdmission();
            var target = new MicrophoneScope(Guid.NewGuid(), 1, "S-1-5-21-1-2-3-1001", 1);
            var offer = microphoneAdmission.Offer(target, hostApproved: true, viewerStarted: true)!;
            await Task.WhenAll(MicrophoneAttachment.Connect(viewerStream, offer.Ticket, ct),
                MicrophoneAttachment.Accept(hostStream, microphoneAdmission, offer, target, ct));
            var frame = new MicrophoneFrame(1, 0, [0xF8, 0xFF, 0xFE], Discontinuity: true);
            await MicrophoneProtocol.Write(viewerStream, frame, ct);
            var received = await MicrophoneProtocol.Read(hostStream, ct);
            if (received.Sequence != frame.Sequence || received.Timestamp100Ns != frame.Timestamp100Ns ||
                !received.Discontinuity || !received.Opus.AsSpan().SequenceEqual(frame.Opus) ||
                !microphoneAdmission.CanWrite(offer, target))
                throw new IOException("Relay changed the microphone frame");
            await endToEndViewer.WriteAsync(new byte[] { 39 }, ct);
            await endToEndHost.ReadExactlyAsync(loaded.AsMemory(0, 1), ct);
            if (loaded[0] != 39) throw new IOException("Control stalled while the microphone relay was open");
            microphoneAdmission.Revoke(offer);
            microphoneAdmission.Release(offer);
            Console.WriteLine("PASS Relay microphone channel rejects system-audio claims and preserves pinned TLS, attachment authorization, RDM2 and control traffic");
        }

        using var fileViewer = await Open(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.File);
        var file = await ReceiveOffer();
        using var fileHost = await Open(DeviceRelayProtocol.HostStreamPath, file.Ticket, file.Kind);
        if (file.Kind != SessionStreamKind.File) throw new IOException("Relay offer was not bound to its channel");
        await endToEndViewer.WriteAsync(new byte[] { 42 }, ct);
        if (await endToEndHost.ReadAsync(loaded.AsMemory(0, 1), ct) != 1 || loaded[0] != 42)
            throw new IOException("Control traffic stalled while an independent file channel was open");
        if (verifyQuota)
        {
            await VerifyConcurrentGroups();
            byte[] block = new byte[DeviceRelayProtocol.BufferSize];
            for (int i = 0; i < 8; i++)
            {
                await fileViewer.SendAsync(block.AsMemory(), WebSocketMessageType.Binary, true, ct);
                if ((await fileHost.ReceiveAsync(block.AsMemory(), ct)).Count != block.Length)
                    throw new IOException("Relay closed the file channel below its quota");
            }
            await fileViewer.SendAsync(new byte[] { 1 }.AsMemory(), WebSocketMessageType.Binary, true, ct);
            try
            {
                if ((await fileHost.ReceiveAsync(block.AsMemory(), ct)).MessageType != WebSocketMessageType.Close)
                    throw new IOException("Relay forwarded a byte beyond the file channel quota");
            }
            catch (WebSocketException) { }
            await endToEndViewer.WriteAsync(new byte[] { 43 }, ct);
            await endToEndHost.ReadExactlyAsync(loaded.AsMemory(0, 1), ct);
            if (loaded[0] != 43) throw new IOException("File quota affected the control channel");

            using var idleViewer = await Open(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.Audio);
            var audio = await ReceiveOffer();
            using var idleHost = await Open(DeviceRelayProtocol.HostStreamPath, audio.Ticket, audio.Kind);
            byte[] marker = [44];
            await idleHost.SendAsync(marker.AsMemory(), WebSocketMessageType.Binary, true, ct);
            if ((await idleViewer.ReceiveAsync(block.AsMemory(), ct)).Count != 1 || block[0] != marker[0])
                throw new IOException("Idle test attachment failed to pair");

            using var idleDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idleDeadline.CancelAfter(TimeSpan.FromSeconds(40));
            var idleElapsed = Stopwatch.StartNew();
            Task idleClosed = Task.WhenAll(WaitForIdleClose(idleViewer), WaitForIdleClose(idleHost));
            // Keep the Host signaling receive loop active so it can process WebSocket keepalive pings.
            var signalRead = signal.ReceiveAsync(new byte[1024].AsMemory(), idleDeadline.Token).AsTask();
            try
            {
                while (await Task.WhenAny(idleClosed, Task.Delay(TimeSpan.FromSeconds(5), idleDeadline.Token)) != idleClosed)
                    await ExchangeControlMarker();
                await idleClosed;
                if (idleElapsed.Elapsed < TimeSpan.FromSeconds(25))
                    throw new IOException("Relay closed the idle attachment early");
                await ExchangeControlMarker();
                if (signalRead.IsCompleted) throw new IOException("Host signaling ended during idle attachment expiry");
            }
            finally
            {
                await idleDeadline.CancelAsync();
                try { await signalRead; }
                catch (OperationCanceledException) when (idleDeadline.IsCancellationRequested) { }
            }
            Console.WriteLine("PASS Relay idle timeout closes an idle attachment while TLS control remains active");

            async Task WaitForIdleClose(ClientWebSocket socket)
            {
                try
                {
                    if ((await socket.ReceiveAsync(new byte[1].AsMemory(), idleDeadline.Token)).MessageType != WebSocketMessageType.Close)
                        throw new IOException("Unexpected payload on the idle Relay attachment");
                }
                catch (WebSocketException) when (!idleDeadline.IsCancellationRequested) { }
            }

            async Task ExchangeControlMarker()
            {
                await endToEndViewer.WriteAsync(marker.AsMemory(), idleDeadline.Token);
                await endToEndHost.ReadExactlyAsync(loaded.AsMemory(0, 1), idleDeadline.Token);
                if (loaded[0] != marker[0]) throw new IOException("Relay changed control data during idle expiry");
                await endToEndHost.WriteAsync(marker.AsMemory(), idleDeadline.Token);
                await endToEndViewer.ReadExactlyAsync(loaded.AsMemory(0, 1), idleDeadline.Token);
                if (loaded[0] != marker[0]) throw new IOException("Relay changed the control echo during idle expiry");
            }
        }
        viewer.Dispose();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if ((await fileViewer.ReceiveAsync(loaded.AsMemory(0, 1), timeout.Token)).MessageType != WebSocketMessageType.Close)
                throw new IOException("Relay session closure leaked an attachment");
        }
        catch (WebSocketException) { }
        await Reject(DeviceRelayProtocol.ViewerPath, group, SessionStreamKind.Audio);
        Console.WriteLine("PASS relay namespace, Host proof and one-use grants, session/channel binding, inner TLS, independent file/control and group cleanup");

        if (hostPath is not null)
        {
            if (ice is null && !relayOnly) await VerifyApprovedCandidateQuery(hostPath, settings, sockets, directory, ct);
            await VerifyRealHost(hostPath, folder, settings, handler, sockets, wire, directory, ct, ice, relayOnly);
        }

        Task<ClientWebSocket> Open(string path, string token, SessionStreamKind? kind = null, ECDsa? key = null) =>
            DeviceRelayProtocol.Open(settings.Origin, path, token, ct, kind, sockets,
                path == DeviceRelayProtocol.ViewerPath ? key ?? streamKey : null, Interlocked.Increment(ref sequence));
        async Task Reject(string path, string token, SessionStreamKind? kind = null, ECDsa? key = null)
        {
            try { using var unexpected = await Open(path, token, kind, key); }
            catch (WebSocketException) { return; }
            throw new IOException("Relay accepted an invalid or replayed ticket");
        }
        async Task<DeviceRelayOffer> ReceiveOffer()
        {
            byte[] buffer = new byte[1024];
            var frame = await signal.ReceiveAsync(buffer.AsMemory(), ct);
            if (frame.MessageType != WebSocketMessageType.Text || !frame.EndOfMessage) throw new IOException("Missing relay offer");
            return JsonSerializer.Deserialize<DeviceRelayOffer>(buffer.AsSpan(0, frame.Count))!;
        }

        async Task<long> VerifyConcurrentGroups()
        {
            const int payloadSize = 8192;
            int samples = soakDuration.HasValue ? 32 : 4;
            using var firstKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var secondKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string firstGroup = await CreateGroup(wire, settings, deviceId, DeviceIdentity.Export(firstKey), ct);
            string secondGroup = await CreateGroup(wire, settings, deviceId, DeviceIdentity.Export(secondKey), ct);
            using var firstViewer = await Open(DeviceRelayProtocol.ViewerPath, firstGroup, SessionStreamKind.Control, firstKey);
            var firstOffer = await ReceiveOffer();
            using var firstHost = await Open(DeviceRelayProtocol.HostStreamPath, firstOffer.Ticket, firstOffer.Kind);
            using var secondViewer = await Open(DeviceRelayProtocol.ViewerPath, secondGroup, SessionStreamKind.Control, secondKey);
            var secondOffer = await ReceiveOffer();
            using var secondHost = await Open(DeviceRelayProtocol.HostStreamPath, secondOffer.Ticket, secondOffer.Kind);

            await Reject(DeviceRelayProtocol.ViewerPath, secondGroup, SessionStreamKind.Audio, firstKey);
            using (var full = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath,
                       new DeviceRelayRequest(settings.ServerId, deviceId, viewerKey), ct))
            {
                if (full.StatusCode != HttpStatusCode.NotFound) throw new IOException("Relay accepted a group beyond its configured capacity");
            }

            await Task.WhenAll(Exchange(firstViewer, firstHost), Exchange(secondHost, secondViewer));
            await firstViewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);

            using var recovery = CancellationTokenSource.CreateLinkedTokenSource(ct);
            recovery.CancelAfter(TimeSpan.FromSeconds(5));
            string replacementGroup;
            while (true)
            {
                using var retry = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath,
                    new DeviceRelayRequest(settings.ServerId, deviceId, viewerKey), recovery.Token);
                if (retry.IsSuccessStatusCode)
                {
                    replacementGroup = (await retry.Content.ReadFromJsonAsync<DeviceRelaySession>(recovery.Token))!.Token;
                    break;
                }
                if (retry.StatusCode != HttpStatusCode.NotFound) retry.EnsureSuccessStatusCode();
                await Task.Delay(50, recovery.Token);
            }

            using var replacementViewer = await Open(DeviceRelayProtocol.ViewerPath, replacementGroup, SessionStreamKind.Control);
            var replacementOffer = await ReceiveOffer();
            using var replacementHost = await Open(DeviceRelayProtocol.HostStreamPath, replacementOffer.Ticket, replacementOffer.Kind);
            await Task.WhenAll(Exchange(secondViewer, secondHost), Exchange(replacementViewer, replacementHost));
            if (soakDuration is null)
                Console.WriteLine("PASS concurrent HTTPS/WSS Relay groups preserve payloads and recover capacity after one disconnects");
            return 4L * samples * payloadSize;

            async Task Exchange(ClientWebSocket sender, ClientWebSocket receiver)
            {
                byte[] sent = RandomNumberGenerator.GetBytes(payloadSize);
                byte[] received = new byte[sent.Length];
                for (int sample = 0; sample < samples; sample++)
                {
                    await sender.SendAsync(sent.AsMemory(), WebSocketMessageType.Binary, true, ct);
                    int offset = 0;
                    while (offset < received.Length)
                    {
                        var frame = await receiver.ReceiveAsync(received.AsMemory(offset), ct);
                        if (frame.MessageType != WebSocketMessageType.Binary || frame.Count == 0)
                            throw new IOException("Relay ended a concurrent group during transfer");
                        offset += frame.Count;
                    }
                    if (!sent.AsSpan().SequenceEqual(received)) throw new IOException("Relay changed concurrent group payloads");
                }
            }
        }
    }

    private static async Task<string> CreateGroup(HttpClient wire, DeviceDirectorySettings settings, string deviceId, string viewerKey, CancellationToken ct)
    {
        using var response = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath, new DeviceRelayRequest(settings.ServerId, deviceId, viewerKey), ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DeviceRelaySession>(ct))!.Token;
    }

    private static async Task VerifyApprovedCandidateQuery(string hostPath, DeviceDirectorySettings settings,
        HttpMessageInvoker sockets, DeviceDirectoryClient directory, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        stop.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = stop.Token;
        using var hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var approved = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var unknown = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string hostApplication = Path.GetFullPath(hostPath);
        bool managedHost = hostApplication.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(managedHost ? "dotnet" : hostApplication)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (managedHost) start.ArgumentList.Add(hostApplication);
        start.ArgumentList.Add("--candidate-relay-fixture");
        start.ArgumentList.Add(DeviceIdentity.Fingerprint(approved));
        using var host = Process.Start(start) ?? throw new IOException("Could not start candidate query fixture");
        var errors = host.StandardError.ReadToEndAsync(ct);
        Task? bridge = null;
        try
        {
            string? line;
            do { line = await host.StandardOutput.ReadLineAsync(ct); }
            while (line is not null && !line.StartsWith("RD_EVENT ", StringComparison.Ordinal));
            if (line is null) throw new IOException("Candidate query fixture did not start: " + await errors);
            using var status = JsonDocument.Parse(line[9..]);
            var endpoint = new IPEndPoint(IPAddress.Loopback, status.RootElement.GetProperty("port").GetInt32());
            string fingerprint = status.RootElement.GetProperty("serverFingerprint").GetString()!;
            var registration = await directory.Register(hostKey, fingerprint, ct) ??
                               throw new IOException("Candidate query Host registration failed");
            var route = new DeviceRelayTarget(settings, registration.DeviceId, fingerprint);
            var keyPair = hostKey.ExportParameters(true);
            bridge = DeviceRelayHost.Run(directory, settings, endpoint, () => ECDsa.Create(keyPair), ct, sockets);
            IPEndPoint[] candidates;
            for (int attempt = 0; ; attempt++)
            {
                try { candidates = await ApprovedCandidateQuery.Fetch(route, approved, ct); break; }
                catch (IOException) when (attempt < 5 && !ct.IsCancellationRequested) { await Task.Delay(100, ct); }
            }
            if (!candidates.Contains(endpoint) || (await ApprovedCandidateQuery.Fetch(route, unknown, ct)).Length != 0)
                throw new IOException("Relay candidate query ignored Host device authorization");
            var substituted = route with { HostFingerprint = new string(fingerprint[0] == 'A' ? 'B' : 'A', 64) };
            try
            {
                await ApprovedCandidateQuery.Fetch(substituted, approved, ct);
                throw new IOException("Candidate query accepted a substituted Host pin");
            }
            catch (AuthenticationException) { }
            var direct = await PinnedControlCandidates.Probe(
                candidates.Select(candidate => new ConnectionEndpoint(candidate.Address.ToString(), candidate.Port)), fingerprint, ct);
            using var tls = direct?.Stream ?? throw new IOException("Published candidate did not establish pinned direct TLS");
            await Wire.Write(tls, HostStatusProtocol.Request, ct);
            if (await Wire.Read(tls, ct, 2048) != HostStatusProtocol.Response)
                throw new IOException("Candidate did not reach the pinned Host on the direct route");
            var statusProbe = await HostStatusProtocol.Probe(new(endpoint.Address.ToString(), endpoint.Port), fingerprint, ct);
            if (!statusProbe.Reachable || statusProbe.RoundTrip is not { } rtt || rtt <= TimeSpan.Zero)
                throw new IOException("Pinned Host status probe did not measure a direct round trip");
            Console.WriteLine("PASS approved directory candidate query crosses Relay and establishes a pinned direct Host connection");
        }
        finally
        {
            await stop.CancelAsync();
            if (bridge is not null)
            {
                try { await bridge; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            host.StandardInput.Close();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await host.WaitForExitAsync(cleanup.Token); }
            catch (OperationCanceledException) { if (!host.HasExited) host.Kill(entireProcessTree: true); }
        }
    }

    private static async Task VerifyRealHost(string hostPath, string folder, DeviceDirectorySettings settings,
        Func<SocketsHttpHandler> handler, HttpMessageInvoker sockets, HttpClient wire, DeviceDirectoryClient directory, CancellationToken ct,
        IceRelayFixture? ice, bool relayOnly)
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var endpoint = (IPEndPoint)reservation.LocalEndpoint;
        reservation.Stop();
        const string user = "relay-fixture";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string root = Path.Combine(folder, "host");
        Directory.CreateDirectory(Path.Combine(root, "host-copy"));
        await File.WriteAllTextAsync(Path.Combine(root, "host-copy", "remote.txt"), "relay clipboard fixture", ct);
        string hostApplication = Path.GetFullPath(hostPath);
        bool managedHost = hostApplication.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(managedHost ? "dotnet" : hostApplication)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string backend = ice?.SequentialCodec == "software" ? "test-software" :
            ice?.WpfDirectControlViewer is null ? "test-clipboard-files" : "test-udp-unavailable";
        if (managedHost) start.ArgumentList.Add(hostApplication);
        foreach (string arg in new[] { "--shell", "--file-root", root, "127.0.0.1",
                     endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), backend }) start.ArgumentList.Add(arg);
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        if (ice?.InterruptHostProbe == true) start.Environment["RELAXDESK_TEST_ICE_NETWORK_CHANGE"] = "1";
        if (ice?.DropDirectControlBinding == true) start.Environment["RELAXDESK_TEST_DROP_DIRECT_CONTROL_BIND"] = "1";
        start.Environment["RELAXDESK_DISABLE_DIRECT_CONTROL_MIGRATION"] = ice?.DisableDirectControlMigration == true ? "1" : "0";
        start.Environment["RELAXDESK_DISABLE_BACKGROUND_ICE"] = ice?.DisableBackgroundIce == true ? "1" : "0";
        using var process = Process.Start(start) ?? throw new IOException("Could not start synthetic Windows Host");
        var errors = process.StandardError.ReadToEndAsync();
        CancellationTokenSource? bridgeStop = null;
        Task? bridge = null;
        bool inputReachedHost = false, heldInputsReleased = false, hostIceCancelled = false, handoffReleased = false;
        bool? nativeResourcesReleased = null;
        bool? hardwareVideoEncoder = null;
        bool migrationDisabledByHost = false;
        int delayRelayControl = 0;
        int delayedViewerWrites = 0, delayedHostWrites = 0;
        const int relayDelayMs = 180;
        Task DelayControlWrite(CancellationToken token, bool viewerSide)
        {
            if (Volatile.Read(ref delayRelayControl) == 0) return Task.CompletedTask;
            if (viewerSide) Interlocked.Increment(ref delayedViewerWrites);
            else Interlocked.Increment(ref delayedHostWrites);
            return Task.Delay(relayDelayMs, token);
        }
        Func<CancellationToken, Task>? delayViewerWrite = ice?.DelayRelayControlFallback == true
            ? token => DelayControlWrite(token, viewerSide: true) : null;
        Func<CancellationToken, Task>? delayHostWrite = ice?.DelayRelayControlFallback == true
            ? token => DelayControlWrite(token, viewerSide: false) : null;
        string? hostSessionEnd = null;
        try
        {
            string fingerprint = (await Event("listening")).GetProperty("serverFingerprint").GetString()!;
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var registration = await directory.Register(key, fingerprint, ct);
            var lookup = await directory.Lookup(registration!.DeviceId, ct);
            var route = new DeviceRelayTarget(settings, lookup!.DeviceId, lookup.HostFingerprint);
            var privateKey = key.ExportParameters(true);
            async Task StartBridge()
            {
                bridgeStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bridge = DeviceRelayHost.Run(directory, settings, endpoint, () => ECDsa.Create(privateKey), bridgeStop.Token, sockets, delayHostWrite);
                for (int attempt = 0; ; attempt++)
                {
                    using var probe = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath,
                        new DeviceRelayRequest(settings.ServerId, route.DeviceId, DeviceIdentity.Export(viewerKey)), ct);
                    if (probe.IsSuccessStatusCode) break;
                    if (attempt == 40) throw new IOException("Host relay bridge did not become available");
                    await Task.Delay(100, ct);
                }
            }
            await StartBridge();

            if (ice is { SequentialDirectControlSessions: > 0 } sequential)
            {
                int sessions = sequential.SequentialDirectControlSessions;
                var idle = ReadHostResources();
                string scenario = ice.MoveControlToDirectTcp ? "direct-control-migration" : "relay-control";
                MediaCodec? requestedCodec = sequential.SequentialCodec switch
                {
                    "deflate" => MediaCodec.DeflateBgra,
                    "software" => MediaCodec.H264,
                    _ => null
                };
                MediaCodec? codec = null;
                var deviceKey = viewerKey.ExportParameters(true);
                for (int iteration = 1; iteration <= sessions; iteration++)
                {
                    using var sessionLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sessionLimit.CancelAfter(TimeSpan.FromSeconds(10));
                    var token = sessionLimit.Token;
                    using var sessionTransport = new DeviceRelayTransport(route, handler(), sockets);
                    using var client = new SessionClient
                    {
                        Transport = sessionTransport,
                        RequestDirectTcp = true,
                        RequestDirectControlMigration = ice.MoveControlToDirectTcp,
                        DeflateOnly = requestedCodec == MediaCodec.DeflateBgra,
                        AllowLoopbackDirectCandidatesForTests = true,
                        OpenDeviceKey = () => ECDsa.Create(deviceKey)
                    };
                    nativeResourcesReleased = null;
                    hardwareVideoEncoder = null;
                    var sessionConnect = client.ConnectWithPassword(route.DeviceId, 48200, fingerprint, user, password,
                        (_, _) => throw new IOException("A pinned session requested fresh trust"), token);
                    var consent = await Event("approval-request");
                    await Send("APPROVE " + consent.GetProperty("sessionId").GetString());
                    await sessionConnect;
                    var video = client.Video;
                    var data = client.Data ?? throw new IOException("Sequential session has no file attachment");
                    var oldControl = client.Control;
                    var firstFrame = await video.Read(token);
                    codec ??= firstFrame.Codec;
                    if (firstFrame.Codec != codec || requestedCodec is { } required && firstFrame.Codec != required)
                        throw new IOException("Sequential sessions did not retain the requested codec");
                    if (firstFrame.Data.Length == 0 || client.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                        throw new IOException("Sequential session did not start on Relay with direct video");
                    var pending = client.ReadControl(token);
                    if (ice.MoveControlToDirectTcp)
                    {
                        while (!client.UsesMigratedDirectControl)
                        {
                            if (pending.IsCompleted) { await pending; pending = client.ReadControl(token); }
                            else await Task.Delay(5, token);
                        }
                        (client.MigratedControlStream ?? throw new IOException("Direct control stream missing")).Dispose();
                        while (client.UsesMigratedDirectControl)
                        {
                            if (pending.IsCompleted) { await pending; pending = client.ReadControl(token); }
                            else await Task.Delay(5, token);
                        }
                    }
                    await client.WriteControl(new("ping-v2", Sequence: 1), token);
                    var reply = await pending;
                    while (reply is not { Kind: "pong-v2", Sequence: 1 }) reply = await client.ReadControl(token);
                    if (client.ReadSessionPaths().Control != SessionPath.Relay || !ReferenceEquals(client.Control, oldControl) ||
                        !ReferenceEquals(client.Video, video) || !ReferenceEquals(client.Data, data) ||
                        (await video.Read(token)).Sequence <= firstFrame.Sequence)
                        throw new IOException("Sequential session did not preserve the original Relay control, video and file attachment");

                    client.Dispose();
                    await Event("session-ended", rejectApproval: true);
                    await Event("listening", rejectApproval: true);
                    if (nativeResourcesReleased != true)
                        throw new IOException($"Host did not confirm native resource cleanup after session {iteration}");
                    Console.WriteLine("ADAPTIVE_CONTROL_CLEANUP " + JsonSerializer.Serialize(new
                    {
                        Scenario = scenario, Codec = codec.ToString(), HostBackend = backend,
                        Session = iteration, HostIdle = idle, HostAfterDisconnect = ReadHostResources(),
                        HostNativeResourcesReleased = nativeResourcesReleased,
                        HostHardwareVideoEncoder = hardwareVideoEncoder,
                        HostTcpStates = ReadHostTcpStates()
                    }));
                }
                await StopBridge();
                int idleSeconds = sessions > 10 ? 20 : 3;
                await Task.Delay(TimeSpan.FromSeconds(idleSeconds), ct);
                var tcpAfterIdle = ReadHostTcpStates();
                if (tcpAfterIdle.Keys.Any(state => state is not (TcpState.TimeWait or TcpState.Closed)))
                    throw new IOException("A connected Host TCP socket remained after the sequential sessions ended");
                Console.WriteLine("ADAPTIVE_CONTROL_IDLE " + JsonSerializer.Serialize(new
                {
                    Scenario = scenario, Codec = codec.ToString(), HostBackend = backend, IdleSeconds = idleSeconds,
                    HostIdle = idle, HostAfterIdle = ReadHostResources(),
                    HostTcpStates = tcpAfterIdle
                }));
                await Send("STOP");
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0) throw new IOException(await errors);
                Console.WriteLine(ice.MoveControlToDirectTcp
                    ? $"PASS {sessions} sequential direct control migrations and Relay fallbacks on one Host process"
                    : $"PASS {sessions} sequential Relay control sessions on one Host process");
                return;
            }

            if (ice?.WpfDirectControlViewer is { } viewerPath)
            {
                string executable = Path.GetFullPath(viewerPath);
                bool managed = executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                var viewerStart = new ProcessStartInfo(managed ? "dotnet" : executable)
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                    RedirectStandardInput = ice.WpfReconnectAfterControlLoss
                };
                if (managed) viewerStart.ArgumentList.Add(executable);
                viewerStart.ArgumentList.Add("--relay-direct-control-contracts");
                if (ice.WpfReconnectAfterControlLoss) viewerStart.ArgumentList.Add("reconnect");
                if (ice.WpfRejectApproval) viewerStart.ArgumentList.Add("reject-approval");
                if (ice.DisableDirectControlMigration) viewerStart.ArgumentList.Add("baseline");
                string? uploadSource = null;
                if (ice.WpfFileReattachWithDirectControl)
                {
                    viewerStart.ArgumentList.Add("file-reattach");
                    uploadSource = Path.Combine(folder, "direct-control-upload.bin");
                    await File.WriteAllBytesAsync(uploadSource, RandomNumberGenerator.GetBytes(3 * 1024 * 1024), ct);
                    viewerStart.Environment["RELAXDESK_TEST_RELAY_UPLOAD"] = uploadSource;
                }
                viewerStart.Environment["RELAXDESK_TEST_RELAY_TARGET"] = JsonSerializer.Serialize(route);
                viewerStart.Environment["RELAXDESK_TEST_RELAY_PASSWORD"] = password;
                string viewerLog = Path.Combine(folder, "wpf-adaptive.log");
                viewerStart.Environment["RELAXDESK_TEST_RELAY_LOG"] = viewerLog;
                using var wpf = Process.Start(viewerStart) ?? throw new IOException("Could not start WPF Viewer");
                try
                {
                    var viewerErrors = wpf.StandardError.ReadToEndAsync(ct);
                    var wpfApproval = Event("approval-request");
                    if (await Task.WhenAny(wpfApproval, wpf.WaitForExitAsync(ct)) != wpfApproval)
                        throw new IOException($"WPF Viewer exited before Host approval: {await viewerErrors}");
                    var initialConsent = await wpfApproval;
                    if (ice.WpfRejectApproval)
                    {
                        await Send("DENY " + initialConsent.GetProperty("sessionId").GetString());
                        var deniedOutput = wpf.StandardOutput.ReadToEndAsync(ct);
                        await wpf.WaitForExitAsync(ct);
                        if (wpf.ExitCode != 0 || !(await deniedOutput).Contains("PASS WPF Host approval rejection stopped before the first frame", StringComparison.Ordinal))
                            throw new IOException(await viewerErrors);
                        var lines = await File.ReadAllLinesAsync(viewerLog, ct);
                        var startLine = lines.Single(line => line.Contains("operation=connect-start reconnect=False", StringComparison.Ordinal));
                        var failureLine = lines.Single(line => line.Contains("operation=first-frame-failure stage=awaiting-approval reconnect=False error_type=HostConsentRejectedException", StringComparison.Ordinal));
                        string correlation = startLine.Split(' ').Single(field => field.StartsWith("correlation_id=", StringComparison.Ordinal));
                        if (!failureLine.Split(' ').Contains(correlation) || correlation == "correlation_id=none" ||
                            lines.Any(line => line.Contains("operation=first-frame ", StringComparison.Ordinal) ||
                                              line.Contains(password, StringComparison.Ordinal) || line.Contains(route.DeviceId, StringComparison.Ordinal)))
                            throw new IOException("WPF rejection diagnostic contained private data or did not match its attempt");
                        Console.WriteLine(startLine);
                        Console.WriteLine(failureLine);
                        await Send("STOP");
                        await process.WaitForExitAsync(ct);
                        if (process.ExitCode != 0) throw new IOException(await errors);
                        return;
                    }
                    await Send("APPROVE " + initialConsent.GetProperty("sessionId").GetString());
                    string passMarker = ice.DisableDirectControlMigration ? "PASS WPF baseline presents direct video with Relay control" : ice.WpfFileReattachWithDirectControl ?
                        "PASS WPF reattached files through Relay" : "PASS WPF Relay direct control";
                    if (ice.WpfReconnectAfterControlLoss)
                    {
                        string? line;
                        while ((line = await wpf.StandardOutput.ReadLineAsync(ct)) is not null && line != "WPF_DIRECT_CONTROL_ACTIVE")
                            Console.WriteLine(line);
                        if (line is null) throw new IOException($"WPF exited before migrating control: {await viewerErrors}");
                        await StopBridge();
                        await wpf.StandardInput.WriteLineAsync("RELAY_STOPPED");
                        await wpf.StandardInput.FlushAsync(ct);
                        await Event("session-ended", rejectApproval: true);
                        await Event("listening", rejectApproval: true);
                        await StartBridge();
                        var recoveringConsent = Event("approval-request");
                        if (await Task.WhenAny(recoveringConsent, wpf.WaitForExitAsync(ct)) != recoveringConsent)
                            throw new IOException($"WPF exited before requesting reconnect: {await viewerErrors}");
                        var reconnectConsent = await recoveringConsent;
                        if (!reconnectConsent.GetProperty("reconnectOnly").GetBoolean() ||
                            reconnectConsent.GetProperty("deviceFingerprint").GetString() != initialConsent.GetProperty("deviceFingerprint").GetString())
                            throw new IOException("WPF recovery changed the device identity or requested fresh approval");
                        await Send("APPROVE " + reconnectConsent.GetProperty("sessionId").GetString());
                        passMarker = "PASS WPF automatically recovered video and control";
                    }
                    var output = wpf.StandardOutput.ReadToEndAsync(ct);
                    await wpf.WaitForExitAsync(ct);
                    string report = await output;
                    Console.Write(report);
                    if (wpf.ExitCode != 0 || !report.Contains(passMarker, StringComparison.Ordinal))
                        throw new IOException(await viewerErrors);
                    var diagnosticLines = await File.ReadAllLinesAsync(viewerLog, ct);
                    string Correlation(string line) => line.Split(' ').Single(field => field.StartsWith("correlation_id=", StringComparison.Ordinal));
                    var firstFrameIds = diagnosticLines.Where(line => line.Contains("operation=first-frame ", StringComparison.Ordinal))
                        .Select(Correlation).ToHashSet();
                    var routeIds = diagnosticLines.Where(line => line.Contains("operation=adaptive_path ", StringComparison.Ordinal))
                        .Select(Correlation).ToHashSet();
                    if (firstFrameIds.Count != (ice.WpfReconnectAfterControlLoss ? 2 : 1) ||
                        firstFrameIds.Contains("correlation_id=none") || !firstFrameIds.IsSubsetOf(routeIds))
                        throw new IOException("Viewer first-frame records did not correlate with their attempt routes");
                    if (!diagnosticLines.Any(line => line.Contains("operation=first-frame after_connect_ms=", StringComparison.Ordinal) &&
                                                     line.Contains(" attempt_ms=", StringComparison.Ordinal)) ||
                        !diagnosticLines.Any(line => line.Contains("operation=adaptive_path ", StringComparison.Ordinal) &&
                                                     line.Contains(ice.DisableDirectControlMigration ? "video_path=PeerTcp control_path=Relay" :
                                                         "video_path=PeerTcp control_path=PeerTcp", StringComparison.Ordinal)) ||
                        diagnosticLines.Any(line => line.Contains(password, StringComparison.Ordinal) || line.Contains(route.DeviceId, StringComparison.Ordinal)))
                        throw new IOException("Viewer diagnostic log omitted the first frame or migrated route, or included private fixture data");
                    if (!ice.WpfFileReattachWithDirectControl && !diagnosticLines.Any(line =>
                            line.Contains("operation=adaptive_path ", StringComparison.Ordinal) &&
                            line.Contains(ice.WpfReconnectAfterControlLoss ? "video_path=Relay control_path=Relay" :
                                "video_path=PeerTcp control_path=Relay", StringComparison.Ordinal)))
                        throw new IOException("Viewer diagnostic log omitted the recovered route");
                    foreach (string line in diagnosticLines.Where(line => line.Contains("operation=first-frame ", StringComparison.Ordinal) ||
                                                                          line.Contains("operation=connect-start reconnect=", StringComparison.Ordinal) ||
                                                                          line.Contains("operation=adaptive_path ", StringComparison.Ordinal)))
                        Console.WriteLine(line);
                    Console.WriteLine("PASS WPF diagnostics record first-frame timing and active routes without the fixture password or device ID");
                    if (uploadSource is not null)
                    {
                        await using var source = File.OpenRead(uploadSource);
                        await using var destination = File.OpenRead(Path.Combine(root, Path.GetFileName(uploadSource)));
                        byte[] expectedHash = await SHA256.HashDataAsync(source, ct);
                        byte[] actualHash = await SHA256.HashDataAsync(destination, ct);
                        if (!expectedHash.AsSpan().SequenceEqual(actualHash))
                            throw new IOException("WPF upload resumed with a different content hash");
                        Console.WriteLine("PASS WPF reattached upload matches the original SHA-256");
                    }
                    await Event("session-ended", rejectApproval: true);
                    await Send("STOP");
                    await process.WaitForExitAsync(ct);
                    if (process.ExitCode != 0) throw new IOException(await errors);
                    return;
                }
                finally
                {
                    if (!wpf.HasExited) wpf.Kill(entireProcessTree: true);
                    await wpf.WaitForExitAsync();
                }
            }

            var changed = route with { HostFingerprint = new string(fingerprint[0] == 'A' ? 'B' : 'A', 64) };
            using (var wrongTransport = new DeviceRelayTransport(changed, handler(), sockets))
            using (var rejected = new SessionClient { Transport = wrongTransport,
                       OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true)) })
            {
                try
                {
                    await rejected.ConnectWithPassword(route.DeviceId, 48200, "", user, password,
                        (presented, _) => Task.FromResult(changed.MatchesFingerprint(presented)), ct);
                    throw new InvalidOperationException("A substituted inner Host fingerprint was accepted");
                }
                catch (AuthenticationException) { }
            }
            await Event("listening", rejectApproval: true);
            var idleHost = ice?.MeasureControlTraffic == true ? ReadHostResources() : null;

            using var unavailableStandbySockets = ice?.StandbyUnavailable == true ? new HttpMessageInvoker(new RejectVideoUpgrade(handler())) : null;
            using var transport = new DeviceRelayTransport(route, handler(), unavailableStandbySockets ?? sockets,
                measureVideo: ice is null || ice.BackgroundRecovery, measureControl: ice?.MeasureControlTraffic == true,
                delayControlWriteForTests: delayViewerWrite);
            var candidateClock = new CandidateClock();
            var pathCache = ice is null && !relayOnly ? new ApprovedDirectPathCache(candidateClock, allowLoopbackForTests: true) : null;
            var profile = Guid.NewGuid();
            using var stalledDirect = pathCache is not null ? new TcpListener(IPAddress.Loopback, 0) : null;
            stalledDirect?.Start();
            bool tcpReconnect = ice?.TcpReconnect == true;
            bool expectDirectTcp = !relayOnly && (ice is null || ice.StartWithDirectTcp);
            using var viewer = new SessionClient { Transport = transport, Network = tcpReconnect ? NetworkMode.Tcp : NetworkMode.Auto,
                DirectPathCache = pathCache, DeviceProfileId = profile,
                RequestQuicRecovery = ice is { BackgroundRecovery: true } or { DisableBackgroundIce: true },
                RequestFileRecovery = ice?.SameSessionFileRecovery == true,
                RequestControlFallback = ice?.SameSessionControlFallback == true,
                RequestDirectControlMigration = ice is { MoveControlToDirectTcp: true } or { DropDirectControlBinding: true } or { ExpectLegacyControl: true },
                RecoverIceAfterTcpReconnect = tcpReconnect,
                OpenRecoveryIceVideo = ice?.OpenRecoveryPath ?? (tcpReconnect ? _ => ice!.Open() : null),
                AdditionalDirectEndpoints = stalledDirect is null ? null :
                    [new("127.0.0.1", ((IPEndPoint)stalledDirect.LocalEndpoint).Port)],
                RequestDirectTcp = expectDirectTcp || !relayOnly && ice is not ({ ExpectUdp: false } or { BackgroundRecovery: true }),
                AllowLoopbackDirectCandidatesForTests = true,
                OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true)), RequestClipboardRecovery = true,
                RequestVideoScaling = ice is null, RequestPointerSync = ice is null,
                OpenIceVideo = ice?.Open, RequestQuicFile = ice?.RequestFile == true, RequestQuicAttachments = ice?.RequestFile == true, RequestQuicControl = ice?.RequestControl == true,
                ConnectQuic = ice?.Connect ?? ((_, _) => throw new IOException("Relay attempted unnegotiated UDP")) };
            bool pinConfirmed = false;
            bool relaySelected = false;
            bool standbyDeclined = false;
            bool directControlUnavailable = false;
            var directAttachments = new HashSet<string>(StringComparer.Ordinal);
            var iceDiagnostics = new List<string>();
            if (ice is { BackgroundRecovery: true } or { InterruptHostProbe: true } or { FailQuicAfterNomination: true })
                viewer.IceRecoveryDiagnostic += iceDiagnostics.Add;
            viewer.ConnectionStepChanged += step =>
            {
                relaySelected |= step == "control-relay-selected";
                standbyDeclined |= step == "media-fallback-unavailable";
                directControlUnavailable |= step == "direct-control-unavailable";
                if (step is "file-direct-selected" or "clipboard-direct-selected" or "audio-direct-selected")
                    directAttachments.Add(step);
            };
            var connecting = viewer.ConnectWithPassword(route.DeviceId, 48200, stalledDirect is null && !tcpReconnect ? "" : fingerprint, user, password, (presented, _) =>
            {
                pinConfirmed = route.MatchesFingerprint(presented) && presented == fingerprint;
                return Task.FromResult(pinConfirmed);
            }, ct, reconnectOnly: tcpReconnect);
            var approval = await Event("approval-request");
            if (connecting.IsCompleted || (stalledDirect is null ? pinConfirmed == tcpReconnect : pinConfirmed || !relaySelected || !stalledDirect.Pending()))
                throw new IOException("Relay session skipped Host approval or selected an unexpected initial path");
            if (pathCache?.Find(profile, fingerprint) is not null)
                throw new IOException("Unapproved Relay session published a direct path");
            long approvedAt = Stopwatch.GetTimestamp();
            await Send("APPROVE " + approval.GetProperty("sessionId").GetString());
            try { await connecting; }
            catch
            {
                using var report = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    while (await process.StandardOutput.ReadLineAsync(report.Token) is { } line)
                        if (line.StartsWith("udp_", StringComparison.Ordinal) || line.StartsWith("admission_", StringComparison.Ordinal) ||
                            line.StartsWith("session_", StringComparison.Ordinal) || line.StartsWith("media_transport=", StringComparison.Ordinal))
                            Console.Error.WriteLine(line);
                }
                catch (OperationCanceledException) when (report.IsCancellationRequested) { }
                throw;
            }
            MediaFrame frame;
            try { frame = await viewer.Video.Read(ct); }
            catch (Exception error) when (ice?.MoveControlToDirectTcp == true && !ct.IsCancellationRequested)
            {
                await Event("session-ended");
                throw new IOException($"Host stopped before presenting the first migration fixture frame: {hostSessionEnd}", error);
            }
            long firstFrameAt = Stopwatch.GetTimestamp();
            double? upgradeMs = null, fallbackMs = null;
            double? directToRelayMs = null, relayToUpgradeMs = null;
            long? relayVideoBytesAtUpgrade = null, relayVideoBytesDuringUpgrade = null;
            string? viewerFallbackReason = null, hostFallbackReason = null;
            ClipboardFiles? clipboardOfferBeforeSoak = null;
            bool initialUdp = ice is { ExpectUdp: true, BackgroundRecovery: false };
            if (frame.Data.Length == 0 || viewer.Video.TransportName != (initialUdp ? "UDP" : "TCP/TLS") || viewer.UsesDirectTcpVideo != expectDirectTcp ||
                viewer.UsesIceVideo != initialUdp || ice is { ExpectUdp: false, BackgroundRecovery: false, StandbyUnavailable: false,
                    SameSessionFileRecovery: false, MoveControlToDirectTcp: false, DropDirectControlBinding: false,
                    MeasureRelayControlBaseline: false, ExpectLegacyControl: false } && viewer.VideoFallback != "ice-direct-unavailable" ||
                viewer.ControlUsesQuic != (ice?.ExpectQuicControl == true) || viewer.FileUsesQuic != (ice?.ExpectQuicFile == true) || viewer.AudioUsesQuic || viewer.ClipboardUsesQuic != (ice?.ExpectQuicFile == true) ||
                !viewer.Features.SequenceEqual(SessionCapabilities.All))
                throw new IOException($"Unexpected Relay session: video={viewer.Video.TransportName}, fallback={viewer.VideoFallback}, ICE={viewer.UsesIceVideo}, " +
                                      $"QUIC control={viewer.ControlUsesQuic}, file={viewer.FileUsesQuic}, audio={viewer.AudioUsesQuic}, clipboard={viewer.ClipboardUsesQuic}, " +
                                      $"features={string.Join(',', viewer.Features)}");
            if (ice?.StandbyUnavailable == true)
            {
                if (!standbyDeclined || viewer.DirectVideoStream is not null ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("Unavailable standby did not preserve the approved direct video path");
                Console.WriteLine("PASS standby Relay unavailable: authenticated direct TCP video continues with the original control connection");
            }
            if (ice?.MoveControlToDirectTcp == true && viewer.ReadSessionPaths().Control != SessionPath.Relay)
                throw new IOException("Control did not start on Relay");
            if (ice?.DropDirectControlBinding == true && Volatile.Read(ref directControlUnavailable))
                throw new IOException("First frame waited for the delayed direct control binding");
            await viewer.WriteControl(new Packet("display-ready-v2", 1, DisplayGeneration: frame.DisplayGeneration), ct);
            long firstPing = 3;
            if (ice?.MoveControlToDirectTcp == true)
            {
                await viewer.WriteControl(InputProtocol.Encode(new("key", VirtualKey: 65, ScanCode: 30), 2, frame.DisplayGeneration), ct);
                await viewer.WriteControl(InputProtocol.Encode(new("button", Button: 1), 3, frame.DisplayGeneration), ct);
                firstPing = 4;
            }
            else await viewer.WriteControl(InputProtocol.Encode(new("move"), 2, frame.DisplayGeneration), ct);
            await viewer.WriteControl(new Packet("ping-v2", firstPing), ct);
            Packet? upgrade = null;
            Task<Packet>? migrationRead = null;
            double? firstFrameToDirectControlMs = null;
            long iceProbePing = 4;
            await using var files = new FileTransferClient(viewer.Data!, ct, maximumBytesPerSecond: 512 * 1024,
                supportsResume: viewer.SupportsFileResume);
            while (true)
            {
                var packet = await viewer.ReadControl(ct);
                if (packet.Kind == QuicRecoveryProtocol.IceOfferKind) upgrade = packet;
                if (packet.Kind == "pong-v2") break;
            }
            if (ice?.DropDirectControlBinding == true)
            {
                if (!directControlUnavailable || viewer.MigratedControlStream is not null ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("A dropped direct control binding did not preserve Relay control and direct video");
                Console.WriteLine($"PASS lost direct control binding preserved the approved session; approval-to-first-frame {Stopwatch.GetElapsedTime(approvedAt, firstFrameAt).TotalMilliseconds:F2} ms");
            }
            if (ice?.ExpectLegacyControl == true)
            {
                if (viewer.SupportsControlFallback || viewer.MigratedControlStream is not null ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("Expected direct video and the original Relay control without migration");
                if (!ice.DisableDirectControlMigration)
                    Console.WriteLine("PASS older Host ignores the direct control capability and retains authorized Relay control with direct TCP video");
            }
            if (ice?.MeasureRelayControlBaseline == true)
            {
                if (viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay) ||
                    viewer.MigratedControlStream is not null)
                    throw new IOException("The baseline did not retain direct video and Relay control");
                Console.WriteLine("ADAPTIVE_CONTROL_SAMPLE " + JsonSerializer.Serialize(new
                {
                    Scenario = "relay-control",
                    ApprovalToFirstFrameMs = Stopwatch.GetElapsedTime(approvedAt, firstFrameAt).TotalMilliseconds
                }));
            }
            if (ice?.MoveControlToDirectTcp == true)
            {
                while (!viewer.UsesMigratedDirectControl)
                {
                    migrationRead = viewer.ReadControl(ct);
                    while (!viewer.UsesMigratedDirectControl && !migrationRead.IsCompleted) await Task.Delay(10, ct);
                    if (!migrationRead.IsCompleted) break;
                    await migrationRead;
                    migrationRead = null;
                }
                firstFrameToDirectControlMs = Stopwatch.GetElapsedTime(firstFrameAt).TotalMilliseconds;
            }
            if (ice?.MeasureControlTraffic == true)
            {
                var expectedControl = ice.MoveControlToDirectTcp ? SessionPath.PeerTcp : SessionPath.Relay;
                var expectedPaths = new SessionPaths(SessionPath.PeerTcp, expectedControl);
                const int requests = 12;
                var hostSamples = new List<HostResourceSample>(requests);
                long trafficStarted = Stopwatch.GetTimestamp();
                var initial = transport.ControlRelayTraffic;
                var activeHost = ReadHostResources();
                long lastFrame = frame.Sequence;
                for (int ping = 0; ping < requests; ping++)
                {
                    long sequence = firstPing + ping + 1;
                    await viewer.WriteControl(new("ping-v2", Sequence: sequence), ct);
                    var reply = await (migrationRead ?? viewer.ReadControl(ct));
                    migrationRead = null;
                    while (reply.Kind != "pong-v2" || reply.Sequence != sequence)
                        reply = await viewer.ReadControl(ct);
                    do { lastFrame = (await viewer.Video.Read(ct)).Sequence; }
                    while (Stopwatch.GetElapsedTime(trafficStarted) < TimeSpan.FromSeconds(ping + 1));
                    if (viewer.ReadSessionPaths() != expectedPaths)
                        throw new IOException("Control traffic measurement changed paths");
                    hostSamples.Add(ReadHostResources());
                }
                var final = transport.ControlRelayTraffic;
                long relayRx = final.ReadBytes - initial.ReadBytes;
                long relayTx = final.WrittenBytes - initial.WrittenBytes;
                if (lastFrame <= frame.Sequence || relayTx <= 0 || (ice.MoveControlToDirectTcp ? relayRx != 0 : relayRx <= 0))
                    throw new IOException("Unexpected steady-state Relay traffic or no advancing video");
                double durationMs = Stopwatch.GetElapsedTime(trafficStarted).TotalMilliseconds;
                viewer.Dispose();
                await Event("session-ended", rejectApproval: true);
                await Event("listening", rejectApproval: true);
                var releasedHost = ReadHostResources();
                if (nativeResourcesReleased != true)
                    throw new IOException("Host did not confirm release of native session resources");
                Console.WriteLine("ADAPTIVE_CONTROL_TRAFFIC " + JsonSerializer.Serialize(new
                {
                    Scenario = ice.MoveControlToDirectTcp ? "direct-control-migration" : "relay-control",
                    DurationMs = durationMs,
                    Requests = requests,
                    RelayReadBytes = relayRx,
                    RelayWrittenBytes = relayTx,
                    HostCpuMs = hostSamples[^1].CpuMs - activeHost.CpuMs,
                    HostPeakWorkingSetBytes = hostSamples.Max(sample => sample.WorkingSetBytes),
                    HostPeakPrivateBytes = hostSamples.Max(sample => sample.PrivateBytes),
                    HostPeakHandles = hostSamples.Max(sample => sample.Handles),
                    HostIdle = idleHost,
                    HostAfterDisconnect = releasedHost,
                    HostNativeResourcesReleased = nativeResourcesReleased
                }));
                await Send("STOP");
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0) throw new IOException(await errors);
                return;
            }
            if (ice?.BackgroundRecovery == true)
            {
                var controlBefore = viewer.Control;
                var dataBefore = viewer.Data;
                var clipboardBefore = viewer.ClipboardData;
                var audioBefore = viewer.AudioData;
                async Task<Packet> ReadIceOffer()
                {
                    while (true)
                    {
                        var packet = await Wire.Read(viewer.Control, ct);
                        if (packet.Kind == QuicRecoveryProtocol.IceOfferKind) return packet;
                    }
                }
                Task<Packet>? pendingOffer = null;
                long? firstRelayFrameAt = null;
                if (ice.StartWithDirectTcp)
                {
                    if (upgrade is not null || viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                        throw new IOException("ICE offered before direct TCP video needed recovery");
                    pendingOffer = ReadIceOffer();
                    long healthyAt = Stopwatch.GetTimestamp();
                    long idleRelayBytes = transport.VideoRelayReceivedBytes;
                    long lastControlPingAt = healthyAt;
                    var directHold = TimeSpan.FromSeconds(ice.DirectTcpSoak ? 35 : 2);
                    do
                    {
                        await viewer.Video.Read(ct);
                        long now = Stopwatch.GetTimestamp();
                        if (Stopwatch.GetElapsedTime(lastControlPingAt, now) >= TimeSpan.FromSeconds(5))
                        {
                            await Wire.Write(viewer.Control, new("ping-v2", Sequence: iceProbePing++), ct);
                            lastControlPingAt = now;
                        }
                    } while (Stopwatch.GetElapsedTime(healthyAt) < directHold);
                    if (pendingOffer.IsCompleted || !viewer.UsesDirectTcpVideo)
                        throw new IOException("An ICE probe displaced healthy direct TCP video");
                    if (ice.DirectTcpSoak && transport.VideoRelayReceivedBytes != idleRelayBytes)
                        throw new IOException("The idle standby received downstream data while direct video was healthy");
                    long directCutAt = Stopwatch.GetTimestamp();
                    long relayBytes = transport.VideoRelayReceivedBytes;
                    (viewer.DirectVideoStream ?? throw new IOException("Direct video did not negotiate standby with ICE enabled")).Dispose();
                    MediaFrame fallback;
                    do { fallback = await viewer.Video.Read(ct); } while (viewer.UsesDirectTcpVideo);
                    if (!fallback.KeyFrame || fallback.Sequence <= frame.Sequence || viewer.VideoFallback != TcpVideoFallbackProtocol.Reason ||
                        transport.VideoRelayReceivedBytes <= relayBytes)
                        throw new IOException("Direct TCP did not restore video over Relay before ICE nomination");
                    firstRelayFrameAt = Stopwatch.GetTimestamp();
                    directToRelayMs = Stopwatch.GetElapsedTime(directCutAt, firstRelayFrameAt.Value).TotalMilliseconds;
                    Console.WriteLine($"PASS direct TCP interruption restores Relay video in {directToRelayMs:F1} ms before ICE recovery");
                    if (ice.DirectTcpSoak) Console.WriteLine("PASS standby Relay survives 35 seconds without video under a 30-second Relay idle timeout");
                }
                if (viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
                    throw new IOException("The initial session path must report Relay for both video and control");
                upgrade ??= await (pendingOffer ?? ReadIceOffer());
                async Task<Task<Packet>> StartProbe(Packet offer)
                {
                    var localDescription = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var probe = viewer.ProbeQuicRecovery(offer, ct, description => localDescription.SetResult(description));
                    await Wire.Write(viewer.Control, await localDescription.Task.WaitAsync(ct), ct);
                    return probe;
                }
                var probe = await StartProbe(upgrade);
                await Wire.Write(viewer.Control, new("ping-v2", Sequence: iceProbePing), ct);
                while (await Wire.Read(viewer.Control, ct) is not { Kind: "pong-v2" } pong || pong.Sequence != iceProbePing) { }
                var result = await probe;
                await Wire.Write(viewer.Control, result, ct);
                if (ice.InterruptHostProbe)
                {
                    var nextOffer = ReadIceOffer();
                    int tcpFrames = 0;
                    while (!nextOffer.IsCompleted)
                    {
                        var interim = await viewer.Video.Read(ct);
                        if (viewer.Video.TransportName != "TCP/TLS" || interim.Sequence <= frame.Sequence || interim.Data.Length == 0)
                            throw new IOException("The cancelled ICE attempt interrupted TCP video during the retry cooldown");
                        tcpFrames++;
                    }
                    var retry = await nextOffer;
                    if (tcpFrames == 0) throw new IOException("No TCP video observed during ICE retry cooldown");
                    if (result.Width != 0 || retry.Sequence != upgrade.Sequence + 1 || retry.QuicTicket == upgrade.QuicTicket)
                        throw new IOException("ICE network change did not create a fresh attempt and ticket");
                    var retryProbe = await StartProbe(retry);
                    result = await retryProbe;
                    await Wire.Write(viewer.Control, result, ct);
                    foreach (string message in iceDiagnostics) Console.WriteLine(message);
                    if (!iceDiagnostics.Contains($"ice_recovery_nomination result=failed attempt={upgrade.Sequence}") ||
                        !iceDiagnostics.Contains($"ice_recovery_quic result=staged attempt={retry.Sequence}"))
                        throw new IOException("Viewer ICE diagnostics did not distinguish the cancelled attempt from the staged retry");
                    Console.WriteLine($"PASS TCP video continued during the ICE retry cooldown: frames={tcpFrames}");
                    Console.WriteLine("PASS interrupted background ICE releases the old attempt and offers a fresh ticket without reconnecting");
                }
                if (ice.ExpectUdp)
                {
                    if (result.Width == 0) throw new IOException("Background ICE did not attach a QUIC transport");
                    MediaFrame firstUdp;
                    do { firstUdp = await viewer.Video.Read(ct); }
                    while (viewer.Video.TransportName != "UDP");
                    if (!firstUdp.KeyFrame || !viewer.UsesIceVideo ||
                        viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerQuic, SessionPath.Relay))
                        throw new IOException("Background ICE video did not begin with a keyframe");
                    if (!iceDiagnostics.Any(line => line.StartsWith($"quic_video_complete frame={firstUdp.Sequence} key=True ", StringComparison.Ordinal)) ||
                        !iceDiagnostics.Any(line => line.StartsWith("quic_video_receive result=selected ", StringComparison.Ordinal)))
                        throw new IOException("Viewer did not diagnose the reassembled QUIC keyframe and its path selection");
                    Console.WriteLine("PASS Viewer diagnoses the completed QUIC keyframe and its path selection");
                    upgradeMs = Stopwatch.GetElapsedTime(firstFrameAt).TotalMilliseconds;
                    if (firstRelayFrameAt is { } relayAt)
                        relayToUpgradeMs = Stopwatch.GetElapsedTime(relayAt).TotalMilliseconds;
                    relayVideoBytesAtUpgrade = transport.VideoRelayReceivedBytes;
                    long observationAt = Stopwatch.GetTimestamp();
                    do { await viewer.Video.Read(ct); }
                    while (Stopwatch.GetElapsedTime(observationAt) < TimeSpan.FromMilliseconds(250));
                    if (viewer.Video.TransportName != "UDP") throw new IOException("Background ICE did not remain active during the measurement window");
                    relayVideoBytesDuringUpgrade = transport.VideoRelayReceivedBytes - relayVideoBytesAtUpgrade.Value;
                    if (ice.BackgroundIdleSoak)
                    {
                        clipboardOfferBeforeSoak = (await ClipboardContentWire.Read(viewer.ClipboardData!, ct)).Update.Content.Files;
                        if (clipboardOfferBeforeSoak is null) throw new IOException("Initial clipboard offer was missing");
                        var endAudioDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        async Task DrainAudioWhileSoaking()
                        {
                            var stream = viewer.AudioData ?? throw new IOException("Audio stream is missing");
                            while (!endAudioDrain.Task.IsCompleted) await AudioProtocol.Read(stream, ct);
                        }
                        var audioDrain = DrainAudioWhileSoaking();
                        try
                        {
                            long healthyAt = Stopwatch.GetTimestamp();
                            long lastPingAt = healthyAt;
                            do
                            {
                                await viewer.Video.Read(ct);
                                if (viewer.Video.TransportName != "UDP") throw new IOException("Recovered ICE video switched before UDP was cut");
                                long now = Stopwatch.GetTimestamp();
                                if (Stopwatch.GetElapsedTime(lastPingAt, now) < TimeSpan.FromSeconds(5)) continue;
                                long heartbeatSequence = ++iceProbePing;
                                await Wire.Write(viewer.Control, new("ping-v2", Sequence: heartbeatSequence), ct);
                                while (await Wire.Read(viewer.Control, ct) is not { Kind: "pong-v2" } pong || pong.Sequence != heartbeatSequence) { }
                                lastPingAt = now;
                            } while (Stopwatch.GetElapsedTime(healthyAt) < TimeSpan.FromSeconds(35));
                        }
                        finally
                        {
                            endAudioDrain.TrySetResult();
                            await audioDrain.WaitAsync(ct);
                        }
                        if (transport.VideoRelayReceivedBytes != relayVideoBytesAtUpgrade + relayVideoBytesDuringUpgrade)
                            throw new IOException("Relay forwarded video while the recovered UDP path was healthy");
                    }
                    if (ice.ValidateRecovered is { } validate) await validate(viewer, ct);
                }
                else if (result.Width != 0 || (await viewer.Video.Read(ct)).Data.Length == 0 || viewer.Video.TransportName != "TCP/TLS")
                    throw new IOException("A rejected ICE upgrade interrupted the TCP video path");
                if (ice.FailQuicAfterNomination)
                {
                    foreach (string message in iceDiagnostics) Console.WriteLine(message);
                    if (!iceDiagnostics.Contains($"ice_recovery_nomination result=nominated attempt={upgrade.Sequence}") ||
                        !iceDiagnostics.Contains($"ice_recovery_quic result=failed attempt={upgrade.Sequence}"))
                        throw new IOException("Viewer ICE diagnostics did not identify the failed QUIC attachment");
                }
                if (viewer.ControlUsesQuic ||
                    !ReferenceEquals(viewer.Control, controlBefore) || !ReferenceEquals(viewer.Data, dataBefore) ||
                    !ReferenceEquals(viewer.AudioData, audioBefore) || !ReferenceEquals(viewer.ClipboardData, clipboardBefore))
                    throw new IOException("Background ICE changed an established business channel");
                Console.WriteLine(ice.ExpectUdp
                    ? "PASS background ICE upgrades TCP video after first frame with unchanged control, file, audio and clipboard"
                    : "PASS an unsuccessful background ICE attempt leaves TCP video and business channels active");

            }
            var rejectedUpgrade = ice is { BackgroundRecovery: true, ExpectUdp: false } ? upgrade : null;
            NetworkMode replacementNetwork = NetworkMode.Tcp;
            async Task CutUdpAndRecover()
            {
                if (ice?.CutUdp is not { } cutUdp) return;
                long cutAt = Stopwatch.GetTimestamp();
                cutUdp();
                if (viewer.ControlUsesQuic)
                {
                    using var loss = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    loss.CancelAfter(TimeSpan.FromSeconds(25));
                    // Continue draining standby video while observing QUIC control failure.
                    async Task ReadUntilFallback()
                    {
                        do { await viewer.Video.Read(loss.Token); }
                        while (viewer.Video.TransportName == "UDP");
                    }
                    var fallbackVideo = ReadUntilFallback();
                    try
                    {
                        while (true) await Wire.Read(viewer.Control, loss.Token);
                    }
                    catch (IOException error) when (!loss.IsCancellationRequested)
                    {
                        var recovery = ConnectionRecovery.EvaluateTransportFailure(error, viewer.VerifiedFingerprint == fingerprint,
                            viewer.ControlUsesQuic, recoveringNetwork: false, usesRelay: true);
                        if (!recovery.Retry || !recovery.ForceTcp || !recovery.RecoveringNetwork)
                            throw new IOException("Client recovery did not select TCP after losing QUIC control", error);
                        replacementNetwork = recovery.ForceTcp ? NetworkMode.Tcp : NetworkMode.Auto;
                    }
                    try { await fallbackVideo; }
                    catch (IOException) when (!loss.IsCancellationRequested) { }
                    Console.WriteLine("PASS loss of the nominated path closes the QUIC control stream");
                    return;
                }
                using var fallback = CancellationTokenSource.CreateLinkedTokenSource(ct);
                fallback.CancelAfter(TimeSpan.FromSeconds(25));
                MediaFrame recovered;
                do { recovered = await viewer.Video.Read(fallback.Token); }
                while (viewer.Video.TransportName == "UDP");
                if (viewer.UsesIceVideo || viewer.Video.TransportName != "TCP/TLS" ||
                    ice.BackgroundRecovery && viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay) ||
                    recovered.Codec == MediaCodec.H264 && !recovered.KeyFrame)
                    throw new IOException("Established P2P video did not recover on Relay");
                fallbackMs = Stopwatch.GetElapsedTime(cutAt).TotalMilliseconds;
                if (ice.BackgroundRecovery)
                {
                    viewerFallbackReason = viewer.VideoFallback;
                    if (ice.StartWithDirectTcp && viewerFallbackReason is not ("udp-host-fallback" or "udp-datagrams-silent" or "udp-interrupted"))
                        throw new IOException("The second fallback reported the earlier direct TCP failure");
                    await Wire.Write(viewer.Control, new("ping-v2", Sequence: 17, QueryVideoQueue: true), fallback.Token);
                    Packet response;
                    do { response = await Wire.Read(viewer.Control, fallback.Token); }
                    while (response is not { Kind: "pong-v2", Sequence: 17 });
                    hostFallbackReason = response.VideoFallbackReason;
                }
                Console.WriteLine("PASS loss of the nominated UDP path switches to Relay in the same approved session");
                if (ice.BackgroundIdleSoak)
                    Console.WriteLine("PASS Relay video standby survives 35 seconds after background ICE upgrade with a 30-second Relay idle limit");
            }

            var audio = await AudioProtocol.Read(viewer.AudioData ?? throw new IOException("Audio stream is missing"), ct);
            if (audio.Data.Length == 0) throw new IOException("Audio is empty");
            if (clipboardOfferBeforeSoak is null && (await ClipboardContentWire.Read(viewer.ClipboardData!, ct)).Update.Content.Files is null)
                throw new IOException("Host clipboard offer was missing");
            if (expectDirectTcp)
            {
                if (!directAttachments.SetEquals(["file-direct-selected", "clipboard-direct-selected", "audio-direct-selected"]))
                    throw new IOException("Business attachments did not use the approved direct TCP path");
                if (viewer.FilePath != SessionPath.PeerTcp || viewer.ClipboardPath != SessionPath.PeerTcp ||
                    viewer.AudioPath != SessionPath.PeerTcp || ice?.MoveControlToDirectTcp != true && viewer.ReadSessionPaths().Control != SessionPath.Relay)
                    throw new IOException("Mixed session statistics mislabeled the active business channels");
                Console.WriteLine($"PASS file, clipboard and audio use pinned direct TCP with {viewer.ReadSessionPaths().Control} control");
            }
            else if (directAttachments.Count != 0) throw new IOException("A direct attachment used an unverified route");
            if (ice?.RequestFile == true) Console.WriteLine(viewer.ClipboardUsesQuic
                ? "PASS TLS audio and QUIC clipboard alongside video"
                : "PASS TLS audio and clipboard attachments through Relay");
            {
                byte[] payload = RandomNumberGenerator.GetBytes(1024 * 1024);
                using var upload = new MemoryStream(payload);
                var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var transferring = files.Upload("uploaded.bin", upload, false, ct, progress: sample =>
                {
                    if (sample.Completed > 0) inFlight.TrySetResult();
                });
                await inFlight.Task.WaitAsync(ct);
                using var controlDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                controlDeadline.CancelAfter(TimeSpan.FromSeconds(1));
                long pingSequence = ice?.BackgroundRecovery == true ? iceProbePing + 1 : firstPing + 1;
                await viewer.WriteControl(new Packet("ping-v2", pingSequence), controlDeadline.Token);
                var response = await (migrationRead?.WaitAsync(controlDeadline.Token) ?? viewer.ReadControl(controlDeadline.Token));
                while (response.Kind != "pong-v2" || response.Sequence != pingSequence)
                    response = await viewer.ReadControl(controlDeadline.Token);
                if (viewer.FileUsesQuic && (await viewer.Video.Read(controlDeadline.Token)).Data.Length == 0)
                    throw new IOException("Video did not deliver a frame during the QUIC upload");
                if (transferring.IsCompleted) throw new IOException("Control was checked only after the file completed");
                await transferring;
                if (!(await File.ReadAllBytesAsync(Path.Combine(root, "uploaded.bin"), ct)).SequenceEqual(payload))
                    throw new IOException("Relay file payload changed");
                if (ice?.DirectTcpSoak == true)
                    Console.WriteLine("PASS first file operation after 35 seconds without a file request verifies the original channel and upload bytes");
                Console.WriteLine(viewer.FileUsesQuic
                    ? "PASS production QUIC file upload with concurrent " + (viewer.ControlUsesQuic ? "QUIC" : "Relay") + " control pong and video"
                    : $"PASS {viewer.ReadSessionPaths().Control} control pong within one second during a paced file upload");
                if (viewer.ControlUsesQuic)
                {
                    var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var download = files.Download("uploaded.bin",
                        length => length == payload.Length ? new DownloadSink(payload) : throw new IOException("Unexpected download size"),
                        ct, progress: sample => { if (sample.Completed > 0) downloading.TrySetResult(); });
                    if (await Task.WhenAny(downloading.Task, download).WaitAsync(ct) == download)
                    {
                        await download;
                        throw new IOException("Download completed before the concurrent control check");
                    }
                    using var downloadDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    downloadDeadline.CancelAfter(TimeSpan.FromSeconds(1));
                    await Wire.Write(viewer.Control, new Packet("ping-v2", 5), downloadDeadline.Token);
                    while (await Wire.Read(viewer.Control, downloadDeadline.Token) is not { Kind: "pong-v2", Sequence: 5 }) { }
                    if ((await viewer.Video.Read(downloadDeadline.Token)).Data.Length == 0 || download.IsCompleted)
                        throw new IOException("QUIC control and video were not checked during the download");
                    await download;
                    Console.WriteLine("PASS production QUIC download with concurrent QUIC control pong and video");
                }
            }
            if (ice?.MoveControlToDirectTcp == true)
            {
                var videoBefore = viewer.Video;
                var fileBefore = viewer.Data;
                if (!viewer.UsesMigratedDirectControl || viewer.ReadSessionPaths().Control != SessionPath.PeerTcp)
                    throw new IOException("The staged connection never became the active direct control path");
                long sequence = 5;
                async Task PingDirect(CancellationToken token)
                {
                    long next = ++sequence;
                    await viewer.WriteControl(new("ping-v2", Sequence: next), token);
                    while (await viewer.ReadControl(token) is not { Kind: "pong-v2" } pong || pong.Sequence != next) { }
                    if (!viewer.UsesMigratedDirectControl)
                        throw new IOException("Control switched away from direct TCP before the injected cut");
                }
                if (ice.ControlIdleSoak)
                {
                    await PingDirect(ct);
                    long started = Stopwatch.GetTimestamp();
                    long lastPing = started;
                    while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(35))
                    {
                        await viewer.Video.Read(ct);
                        if (Stopwatch.GetElapsedTime(lastPing) < TimeSpan.FromSeconds(5)) continue;
                        await PingDirect(ct);
                        lastPing = Stopwatch.GetTimestamp();
                    }
                }
                using var handoff = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handoff.CancelAfter(TimeSpan.FromSeconds(8));
                var handoffToken = handoff.Token;
                await PingDirect(handoffToken);
                if (ice.CutControlStandbyFirst)
                {
                    await StopBridge();
                    await PingDirect(handoffToken);
                    if (!ReferenceEquals(videoBefore, viewer.Video) || !ReferenceEquals(fileBefore, viewer.Data) ||
                        (await viewer.Video.Read(handoffToken)).Sequence <= frame.Sequence ||
                        !(await files.List("", 0, handoffToken)).Any(entry => entry is { Path: "uploaded.bin", Directory: false, Length: 1048576 }))
                        throw new IOException("The standby Relay disconnect interrupted the direct session");
                    Console.WriteLine("PASS loss of standby Relay preserves active direct control, video and files");

                    var direct = viewer.MigratedControlStream ?? throw new IOException("Direct control stream missing");
                    await direct.ShutdownAsync().WaitAsync(handoffToken);
                    TransportRecovery recovery;
                    try
                    {
                        while (true) await viewer.ReadControl(handoffToken);
                    }
                    catch (IOException error) when (ConnectionRecovery.IsTransient(error) && !handoffToken.IsCancellationRequested)
                    {
                        recovery = ConnectionRecovery.EvaluateTransportFailure(error, viewer.VerifiedFingerprint == fingerprint,
                            viewer.RequiresTcpRecovery, recoveringNetwork: false, usesRelay: true);
                    }
                    if (recovery is not { Retry: true, ForceTcp: true, RecoveringNetwork: true })
                        throw new IOException("Losing both control paths did not select bounded TCP recovery");
                    viewer.Dispose();
                    await Event("session-ended", rejectApproval: true);
                    await Event("listening", rejectApproval: true);

                    await StartBridge();
                    using var recoveredTransport = new DeviceRelayTransport(route, handler(), sockets);
                    using (var recovered = new SessionClient
                           {
                               Transport = recoveredTransport,
                               Network = NetworkMode.Tcp,
                               OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true))
                           })
                    {
                        var reconnect = recovered.ConnectWithPassword(route.DeviceId, 48200, fingerprint, user, password,
                            (_, _) => throw new IOException("Recovery requested fresh trust"), ct, reconnectOnly: true);
                        var request = await Event("approval-request");
                        if (!request.GetProperty("reconnectOnly").GetBoolean() ||
                            request.GetProperty("deviceFingerprint").GetString() != DeviceIdentity.Fingerprint(viewerKey))
                            throw new IOException("Recovery failed to retain reconnect-only admission for the original device");
                        await Send("APPROVE " + request.GetProperty("sessionId").GetString());
                        await reconnect;
                        if (recovered.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay) ||
                            (await recovered.Video.Read(ct)).Data.Length == 0)
                            throw new IOException("The recovered session did not receive video over Relay");
                        await recovered.WriteControl(new("ping-v2", Sequence: 1), ct);
                        while (await recovered.ReadControl(ct) is not { Kind: "pong-v2", Sequence: 1 }) { }
                    }
                    await Event("session-ended", rejectApproval: true);
                    await Send("STOP");
                    await process.WaitForExitAsync(ct);
                    if (process.ExitCode != 0) throw new IOException(await errors);
                    Console.WriteLine("PASS losing both paths selects reconnect-only TCP and restores Relay video and control with the same pinned identity");
                    return;
                }
                long relayPing = ++sequence;
                long cutAt = Stopwatch.GetTimestamp();
                if (ice.DelayRelayControlFallback) Volatile.Write(ref delayRelayControl, 1);
                (viewer.MigratedControlStream ?? throw new IOException("Direct control stream missing")).Dispose();
                var pending = viewer.ReadControl(handoffToken);
                while (viewer.UsesMigratedDirectControl && !pending.IsCompleted) await Task.Delay(10, handoffToken);
                await viewer.WriteControl(new("ping-v2", Sequence: relayPing), handoffToken);
                var reply = await pending;
                while (reply.Kind != "pong-v2" || reply.Sequence != relayPing) reply = await viewer.ReadControl(handoffToken);
                double relayResponseMs = Stopwatch.GetElapsedTime(cutAt).TotalMilliseconds;
                Volatile.Write(ref delayRelayControl, 0);
                if (ice.DelayRelayControlFallback)
                {
                    if (relayResponseMs < 2 * relayDelayMs || delayedViewerWrites == 0 || delayedHostWrites == 0)
                        throw new IOException("Control recovered before the injected Relay round-trip delay");
                    Console.WriteLine($"PASS original Relay control recovered with {relayDelayMs} ms per directional message write " +
                                      $"(Viewer writes={delayedViewerWrites}, Host writes={delayedHostWrites})");
                }
                if (viewer.ReadSessionPaths().Control != SessionPath.Relay || !ReferenceEquals(videoBefore, viewer.Video) ||
                    !ReferenceEquals(fileBefore, viewer.Data) || (await viewer.Video.Read(handoffToken)).Sequence <= frame.Sequence)
                    throw new IOException("Direct control loss did not restore the original Relay control session");
                Console.WriteLine("PASS active Relay control migrated to pinned direct TCP, then recovered on the original Relay stream with video and files intact");
                if (ice.ControlIdleSoak)
                    Console.WriteLine("PASS migrated direct control preserved the original Relay after 35 seconds under a 30-second Relay idle timeout");
                Console.WriteLine("ADAPTIVE_CONTROL_SAMPLE " + JsonSerializer.Serialize(new
                {
                    Scenario = "direct-control-migration",
                    ApprovalToFirstFrameMs = Stopwatch.GetElapsedTime(approvedAt, firstFrameAt).TotalMilliseconds,
                    FirstFrameToDirectControlMs = firstFrameToDirectControlMs,
                    DirectCutToRelayPongMs = relayResponseMs
                }));
            }
            else if (ice?.SameSessionControlFallback == true)
            {
                long controlSequence = 5;
                async Task CheckPong(CancellationToken token)
                {
                    long sequence = ++controlSequence;
                    await viewer.WriteControl(new("ping-v2", Sequence: sequence), token);
                    while (await viewer.ReadControl(token) is not { Kind: "pong-v2" } pong || pong.Sequence != sequence) { }
                }
                if (ice.ControlIdleSoak)
                {
                    await CheckPong(ct);
                    long heldAt = Stopwatch.GetTimestamp();
                    long lastPingAt = heldAt;
                    do
                    {
                        await viewer.Video.Read(ct);
                        long now = Stopwatch.GetTimestamp();
                        if (Stopwatch.GetElapsedTime(lastPingAt, now) < TimeSpan.FromSeconds(5)) continue;
                        await CheckPong(ct);
                        lastPingAt = now;
                    } while (Stopwatch.GetElapsedTime(heldAt) < TimeSpan.FromSeconds(35));
                    if (!viewer.ControlUsesQuic || viewer.Video.TransportName != "UDP")
                        throw new IOException("The original control or video switched early during the idle standby test");
                }
                using var handoffDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handoffDeadline.CancelAfter(TimeSpan.FromSeconds(8));
                var handoffToken = handoffDeadline.Token;
                await viewer.WriteControl(InputProtocol.Encode(new("key", VirtualKey: 65, ScanCode: 30), ++controlSequence, frame.DisplayGeneration), handoffToken);
                await viewer.WriteControl(InputProtocol.Encode(new("button", Button: 1), ++controlSequence, frame.DisplayGeneration), handoffToken);
                await CheckPong(handoffToken);
                var originalVideo = viewer.Video;
                viewer.Control.Dispose();
                var pending = viewer.ReadControl(handoffToken);
                while (viewer.ControlUsesQuic && !pending.IsCompleted) await Task.Delay(10, handoffToken);
                long handoffPing = ++controlSequence;
                await viewer.WriteControl(new("ping-v2", Sequence: handoffPing), handoffToken);
                var response = await pending;
                while (response.Kind != "pong-v2" || response.Sequence != handoffPing) response = await viewer.ReadControl(handoffToken);
                var continued = await viewer.Video.Read(handoffToken);
                if (viewer.ControlUsesQuic || !ReferenceEquals(viewer.Video, originalVideo) || continued.Sequence <= frame.Sequence ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerQuic, SessionPath.Relay))
                    throw new IOException("Control fallback did not retain the same QUIC video session");
                Console.WriteLine("PASS failed QUIC control moves to the original pinned Relay TLS while the same QUIC video stream continues");
                if (ice.ControlIdleSoak)
                {
                    Console.WriteLine("PASS original TLS control survived a 35-second standby under a 30-second Relay idle timeout");
                    ice.CutUdp!();
                    MediaFrame relayFrame;
                    do { relayFrame = await viewer.Video.Read(handoffToken); }
                    while (viewer.Video.TransportName == "UDP");
                    if (!relayFrame.KeyFrame || viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
                        throw new IOException("The idle video standby did not deliver a Relay key frame after loss of ICE");
                    await CheckPong(handoffToken);
                    Console.WriteLine("PASS the idle TLS video standby also restores a key frame without losing the recovered control path");
                }
            }
            else if (viewer.ControlUsesQuic)
            {
                using var fallback = CancellationTokenSource.CreateLinkedTokenSource(ct);
                fallback.CancelAfter(TimeSpan.FromSeconds(8));
                await Wire.Write(viewer.Media!, new Packet("media-fallback-v2"), fallback.Token);
                do { await viewer.Video.Read(fallback.Token); }
                while (viewer.Video.TransportName == "UDP");
                await Wire.Write(viewer.Control, new Packet("ping-v2", 6), fallback.Token);
                while (await Wire.Read(viewer.Control, fallback.Token) is not { Kind: "pong-v2", Sequence: 6 }) { }
                Console.WriteLine("PASS video-only TCP fallback keeps the healthy QUIC control stream responsive");
                await Wire.Write(viewer.Control, InputProtocol.Encode(new("key", VirtualKey: 65, ScanCode: 30), 7, frame.DisplayGeneration), fallback.Token);
                await Wire.Write(viewer.Control, InputProtocol.Encode(new("button", Button: 1), 8, frame.DisplayGeneration), fallback.Token);
                await Wire.Write(viewer.Control, new Packet("ping-v2", 9), fallback.Token);
                while (await Wire.Read(viewer.Control, fallback.Token) is not { Kind: "pong-v2", Sequence: 9 }) { }
            }
            await using var resume = new TransferResumeState();
            bool sameSessionFileRecovery = ice?.SameSessionFileRecovery == true;
            if (sameSessionFileRecovery && (!viewer.SupportsFileRecovery || !viewer.FileUsesDirectTcp))
                throw new IOException("The fixture did not negotiate direct file recovery");
            bool interruptTcpUpload = (ice is null || sameSessionFileRecovery) && viewer.SupportsFileResume;
            byte[]? interruptedPayload = viewer.ControlUsesQuic || interruptTcpUpload
                ? RandomNumberGenerator.GetBytes(6 * 1024 * 1024) : null;
            using var interruptedUpload = interruptedPayload is null ? null : new MemoryStream(interruptedPayload);
            if (interruptedUpload is not null && !interruptTcpUpload)
            {
                if (!viewer.FileUsesQuic || !viewer.SupportsFileResume || viewer.FileScope is null)
                    throw new IOException("QUIC fixture did not negotiate a resumable file channel");
                var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var interrupted = files.Upload("resumed.bin", interruptedUpload, false, ct,
                    progress: sample => { if (sample.Completed >= 128 * 1024) partial.TrySetResult(); }, resume: resume);
                if (await Task.WhenAny(partial.Task, interrupted).WaitAsync(ct) == interrupted)
                {
                    await interrupted;
                    throw new IOException("QUIC upload completed before the network cut");
                }
                await CutUdpAndRecover();
                try
                {
                    await interrupted.WaitAsync(ct);
                    throw new InvalidOperationException("Interrupted QUIC upload unexpectedly completed");
                }
                catch (IOException) when (resume.Available) { }
            }
            else if (ice?.ControlIdleSoak != true) await CutUdpAndRecover();
            if (ice is null)
            {
                if (!viewer.SupportsVideoScaling || viewer.VideoSettings is not { } current)
                    throw new IOException("Host did not negotiate scaling for the Relay fixture");
                var request = current with { MaximumHeight = 720 };
                await Wire.Write(viewer.Control, new Packet(VideoSettingsProtocol.RequestKind, 5,
                    VideoVersion: VideoSettingsProtocol.Version, VideoSettings: request), ct);
                MediaFrame scaledFrame;
                do { scaledFrame = await viewer.Video.Read(ct); }
                while (scaledFrame.VideoGeneration == current.Generation);
                var size = VideoSettingsProtocol.EncodedSize(frame.Width, frame.Height, 720);
                if ((scaledFrame.Width, scaledFrame.Height) != size || size == (frame.Width, frame.Height) ||
                    !scaledFrame.KeyFrame || scaledFrame.DisplayGeneration != frame.DisplayGeneration)
                    throw new IOException("Resolution change did not publish a scaled keyframe on the same display");
                Packet state;
                do { state = await Wire.Read(viewer.Control, ct); }
                while (state.Kind != VideoSettingsProtocol.StateKind);
                if (state.Sequence != 5 || state.VideoSettings != request with { Generation = scaledFrame.VideoGeneration })
                    throw new IOException("Resolution change did not acknowledge the scaled video generation");
                Console.WriteLine(relayOnly
                    ? "PASS Host scales the encoded frame and retains display geometry over TCP Relay video"
                    : "PASS Host scales the encoded frame and retains display geometry over direct TCP video with Relay control");
            }
            if (viewer.UsesDirectTcpVideo)
            {
                var recovery = ConnectionRecovery.EvaluateTransportFailure(new EndOfStreamException("Simulated direct video path loss"),
                    viewer.VerifiedFingerprint == fingerprint, viewer.RequiresTcpRecovery, recoveringNetwork: false, usesRelay: true);
                if (recovery is not { Retry: true, ForceTcp: true, RecoveringNetwork: true })
                    throw new IOException("Direct TCP video loss did not select Relay-only reconnect");
                replacementNetwork = recovery.ForceTcp ? NetworkMode.Tcp : NetworkMode.Auto;
                Console.WriteLine("PASS simulated direct TCP video loss selects Relay-only recovery");
                if (ice is null)
                {
                    var controlBefore = viewer.Control;
                    long videoAtFallback = transport.VideoRelayReceivedBytes;
                    (viewer.DirectVideoStream ?? throw new IOException("Direct TCP video did not negotiate Relay standby")).Dispose();
                    MediaFrame recovered;
                    do { recovered = await viewer.Video.Read(ct); } while (viewer.UsesDirectTcpVideo);
                    if (!recovered.KeyFrame || !ReferenceEquals(controlBefore, viewer.Control) ||
                        viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay) ||
                        viewer.VideoFallback != TcpVideoFallbackProtocol.Reason ||
                        transport.VideoRelayReceivedBytes <= videoAtFallback)
                        throw new IOException($"Direct video fallback mismatch: keyframe={recovered.KeyFrame}, codec={recovered.Codec}, " +
                                              $"same_control={ReferenceEquals(controlBefore, viewer.Control)}, paths={viewer.ReadSessionPaths()}, " +
                                              $"reason={viewer.VideoFallback}, relay_delta={transport.VideoRelayReceivedBytes - videoAtFallback}");
                    await Wire.Write(viewer.Control, new("ping-v2", Sequence: 15), ct);
                    while (await Wire.Read(viewer.Control, ct) is not { Kind: "pong-v2", Sequence: 15 }) { }
                    Console.WriteLine("PASS direct TCP video interruption restores a keyframe over Relay without reconnecting or replacing control");
                }
            }
            if (rejectedUpgrade is not null)
            {
                var settle = Stopwatch.StartNew();
                while (settle.Elapsed < TimeSpan.FromSeconds(3)) await viewer.Video.Read(ct);
                await Wire.Write(viewer.Control, QuicRecoveryProtocol.Result(rejectedUpgrade.Sequence, 0), ct);
                await Wire.Write(viewer.Control, new("ping-v2", Sequence: 15), ct);
                using var pingDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pingDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                while (await Wire.Read(viewer.Control, pingDeadline.Token) is not { Kind: "pong-v2", Sequence: 15 }) { }
                Console.WriteLine("PASS late result for a completed ICE attempt leaves the authenticated control session active");
            }
            if (interruptTcpUpload)
            {
                using var stopVideoDrain = CancellationTokenSource.CreateLinkedTokenSource(ct);
                async Task DrainFallbackVideo()
                {
                    try { while (true) await viewer.Video.Read(stopVideoDrain.Token); }
                    catch (OperationCanceledException) when (stopVideoDrain.IsCancellationRequested) { }
                }
                var videoDrain = sameSessionFileRecovery || viewer.DirectVideoStream is not null && !viewer.UsesDirectTcpVideo
                    ? DrainFallbackVideo() : Task.CompletedTask;
                var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var interrupted = new TaskCompletionSource<IOException>(TaskCreationOptions.RunContinuationsAsynchronously);
                files.TransportInterrupted += error => interrupted.TrySetResult(error);
                var upload = files.Upload("resumed.bin", interruptedUpload!, false, ct, resume: resume,
                    progress: sample => { if (sample.Completed >= 128 * 1024) partial.TrySetResult(); });
                if (await Task.WhenAny(partial.Task, upload).WaitAsync(ct) == upload)
                {
                    await upload;
                    throw new IOException("TCP upload completed before the route interruption");
                }
                if (viewer.FileUsesDirectTcp) viewer.Data!.Dispose();
                else await StopBridge();
                try
                {
                    await upload.WaitAsync(ct);
                    throw new InvalidOperationException("Interrupted TCP upload unexpectedly completed");
                }
                catch (IOException) when (resume.Available) { }
                if (viewer.FileUsesDirectTcp)
                {
                    var failure = await interrupted.Task.WaitAsync(ct);
                    if (sameSessionFileRecovery)
                    {
                        var oldControl = viewer.Control;
                        var oldVideo = viewer.Video;
                        Packet offer;
                        do { offer = await Wire.Read(oldControl, ct); }
                        while (offer.Kind != FileRecoveryProtocol.OfferKind);
                        var stream = await viewer.ReattachFile(offer, ct);
                        try
                        {
                            await viewer.ReattachFile(offer, ct);
                            throw new IOException("A file recovery offer could be replayed");
                        }
                        catch (AuthenticationException) { }
                        await using var replacementFiles = new FileTransferClient(stream, ct, supportsResume: true);
                        await replacementFiles.Upload("resumed.bin", interruptedUpload!, false, ct, resume: resume);
                        await using var written = File.OpenRead(Path.Combine(root, "resumed.bin"));
                        if (resume.LastStartOffset is <= 0 || resume.LastStartOffset >= interruptedUpload!.Length ||
                            !(await SHA256.HashDataAsync(written, ct)).SequenceEqual(SHA256.HashData(interruptedPayload!)) ||
                            !ReferenceEquals(viewer.Control, oldControl) || !ReferenceEquals(viewer.Video, oldVideo) ||
                            viewer.FilePath != SessionPath.Relay || videoDrain.IsCompleted)
                            throw new IOException("File recovery did not preserve the session and verified file prefix");
                        Console.WriteLine($"PASS file reattached through Relay and resumed at byte {resume.LastStartOffset} with matching SHA-256 and the original video and control");
                    }
                    else
                    {
                        var recovery = ConnectionRecovery.EvaluateTransportFailure(failure, viewer.VerifiedFingerprint == fingerprint,
                            viewer.RequiresTcpRecovery, recoveringNetwork: false, usesRelay: true);
                        if (recovery is not { Retry: true, ForceTcp: true, RecoveringNetwork: true })
                            throw new IOException("A direct file-only transport interruption did not select TCP recovery");
                    }
                    await Wire.Write(viewer.Control, new("ping-v2", Sequence: 16), ct);
                    try { while (await Wire.Read(viewer.Control, ct) is not { Kind: "pong-v2", Sequence: 16 }) { } }
                    catch (IOException error)
                    {
                        await Event("session-ended");
                        throw new IOException($"Relay control closed after the direct file interruption. {hostSessionEnd}", error);
                    }
                    await stopVideoDrain.CancelAsync();
                    await videoDrain;
                    await StopBridge();
                    if (!sameSessionFileRecovery)
                        Console.WriteLine("PASS an isolated direct file channel failure requests TCP recovery while Relay control responds");
                }
            }
            else await StopBridge();
            viewer.Dispose();
            await Event("session-ended");
            if (ice?.DisableDirectControlMigration == true)
            {
                if (!migrationDisabledByHost)
                    throw new IOException("Host did not confirm that the migration rollback switch was applied");
                Console.WriteLine("PASS Host rollback keeps authorized Relay control and direct TCP video");
            }
            if (!inputReachedHost) throw new IOException("Synthetic Host did not accept the remote input through Relay");
            if (ice is { SameSessionControlFallback: true } or { MoveControlToDirectTcp: true })
            {
                if (!handoffReleased) throw new IOException("The Host did not release both held inputs at control handoff");
                Console.WriteLine("PASS control handoff released the held key and mouse button before accepting TCP control");
            }
            else if (ice?.ExpectQuicControl == true)
            {
                if (!heldInputsReleased) throw new IOException("Host did not release the held key and button before reconnecting");
                Console.WriteLine("PASS Host released held keyboard and mouse input before Relay reconnect");
            }
            await Event("listening");
            if (pathCache is not null)
            {
                if (pathCache.Read(profile, fingerprint).Endpoint != new ConnectionEndpoint(endpoint.Address.ToString(), endpoint.Port))
                    throw new IOException("Successfully bound direct video did not populate the approved path cache");
                candidateClock.Advance(TimeSpan.FromMinutes(4));
                using var offlineDirectory = new DeviceRelayTransport(route);
                using var offline = new SessionClient
                {
                    PathPreference = ConnectionPathPreference.DirectOnly,
                    Transport = offlineDirectory, DirectPathCache = pathCache, DeviceProfileId = profile,
                    OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true))
                };
                var offlineConnect = offline.ConnectWithPassword(route.DeviceId, 48200, fingerprint, user, password,
                    (_, _) => throw new IOException("Cached path requested fresh trust"), ct);
                var request = await Event("approval-request");
                await Send("APPROVE " + request.GetProperty("sessionId").GetString());
                await offlineConnect;
                if (offline.DirectControlEndpoint?.Port != endpoint.Port || (await offline.Video.Read(ct)).Data.Length == 0)
                    throw new IOException("The approved path did not establish direct control and video without the directory");
                candidateClock.Advance(TimeSpan.FromMinutes(1));
                if (pathCache.Find(profile, fingerprint) != offline.DirectControlEndpoint)
                    throw new IOException("The authorized offline direct session did not refresh its verified endpoint");
                offline.Dispose();
                await Event("session-ended");
                await Event("listening");
                Console.WriteLine("PASS approved direct video path enables a later direct session with no directory or Relay");
                Console.WriteLine("PASS authorized offline direct session refreshes its identity-bound candidate lifetime");

                var specifiedEndpoint = new ConnectionEndpoint(endpoint.Address.ToString(), endpoint.Port);
                await VerifySpecifiedPath(reconnectOnly: false);
                await VerifySpecifiedPath(reconnectOnly: true);
                Console.WriteLine("PASS specified endpoint carries approved pinned video, control and attachments through a TCP reconnect with the directory offline");

                async Task VerifySpecifiedPath(bool reconnectOnly)
                {
                    using var specified = new SessionClient
                    {
                        PathPreference = ConnectionPathPreference.SpecifiedDirect,
                        RequiredDirectEndpoint = specifiedEndpoint,
                        Transport = new OfflineDirectoryTransport(),
                        Network = reconnectOnly ? NetworkMode.Tcp : NetworkMode.Auto,
                        OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true))
                    };
                    var specifiedConnect = specified.ConnectWithPassword(route.DeviceId, 48200, fingerprint, user, password,
                        (_, _) => throw new IOException("Specified path requested fresh trust"), ct, reconnectOnly: reconnectOnly);
                    var specifiedApproval = await Event("approval-request");
                    if (specifiedApproval.GetProperty("reconnectOnly").GetBoolean() != reconnectOnly ||
                        specifiedApproval.GetProperty("deviceFingerprint").GetString() != DeviceIdentity.Fingerprint(viewerKey))
                        throw new IOException("Specified path changed the Viewer device proof or reconnect mode");
                    await Send("APPROVE " + specifiedApproval.GetProperty("sessionId").GetString());
                    await specifiedConnect;
                    if (specified.DirectControlEndpoint != specifiedEndpoint || specified.ReadSessionPaths() != new SessionPaths(SessionPath.DirectTcp, SessionPath.DirectTcp) ||
                        specified.FilePath != SessionPath.DirectTcp || specified.ClipboardPath != SessionPath.DirectTcp || specified.AudioPath != SessionPath.DirectTcp ||
                        (await specified.Video.Read(ct)).Data.Length == 0)
                        throw new IOException("The specified pinned endpoint did not carry video, control and all permitted attachments");
                    await Wire.Write(specified.Control, new("ping-v2", Sequence: 1), ct);
                    while (await Wire.Read(specified.Control, ct) is not { Kind: "pong-v2", Sequence: 1 }) { }
                    specified.Dispose();
                    await Event("session-ended");
                    await Event("listening");
                }
            }
            await StartBridge();
            var unavailableAlias = route with { DeviceId = route.DeviceId == "100000000" ? "100000001" : "100000000" };
            var wrongDirectoryPin = unavailableAlias with { Directory = settings with { CertificateSha256 = new string('A', 64) } };
            using (var refused = new DeviceRelayTransport(wrongDirectoryPin, [route]))
            {
                try
                {
                    var wronglyOpened = await refused.OpenAsync(route.DeviceId, 48200, SessionStreamKind.Control, ct);
                    wronglyOpened.Stream.Dispose();
                    throw new IOException("Directory alias selection ignored an authentication failure");
                }
                catch (AuthenticationException) { }
            }
            using (var newTransport = new DeviceRelayTransport(unavailableAlias, [route]))
            using (var recovered = new SessionClient { Transport = newTransport,
                       PathPreference = pathCache is null ? ConnectionPathPreference.Automatic : ConnectionPathPreference.RelayOnly,
                       Network = pathCache is null ? replacementNetwork : NetworkMode.Auto,
                       OpenIceVideo = pathCache is null ? null : () => throw new InvalidOperationException("Relay-only attempted ICE"),
                       ConnectQuic = pathCache is null ? null : (_, _) => throw new InvalidOperationException("Relay-only attempted QUIC"),
                       DirectPathCache = pathCache, DeviceProfileId = profile,
                       OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true)) })
            {
                var reconnect = recovered.ConnectWithPassword(route.DeviceId, 48200, fingerprint, user, password,
                    (_, _) => throw new IOException("Pinned recovery requested fresh trust"), ct, reconnectOnly: true);
                var request = await Event("approval-request");
                // The synthetic fixture supplies the local decision which the production
                // HostShell derives from its existing trusted-device store.
                if (!request.GetProperty("reconnectOnly").GetBoolean() || request.GetProperty("deviceFingerprint").GetString() !=
                    DeviceIdentity.Fingerprint(viewerKey)) throw new IOException("Recovery changed device identity or allowed fresh approval");
                await Send("APPROVE " + request.GetProperty("sessionId").GetString());
                await reconnect;
                if (newTransport.Target != route)
                    throw new IOException("Unavailable primary directory did not select the identity-bound alias");
                if (recovered.DirectControlEndpoint is not null || recovered.UsesDirectTcpVideo ||
                    recovered.Video.TransportName != "TCP/TLS" || (await recovered.Video.Read(ct)).Data.Length == 0)
                    throw new IOException("Replacement Relay route did not resume video");
                if (recovered.ControlUsesQuic || recovered.Data is null || recovered.ClipboardData is null || recovered.AudioData is null)
                    throw new IOException("Replacement Relay route did not reattach all permitted channels");
                if (recovered.FilePath != SessionPath.Relay || recovered.ClipboardPath != SessionPath.Relay ||
                    recovered.AudioPath != SessionPath.Relay)
                    throw new IOException("Replacement session statistics did not report the restored Relay routes");
                if (pathCache is not null && recovered.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
                    throw new IOException("Relay-only recovery selected a cached direct video or control path");
                Console.WriteLine("PASS unavailable primary directory uses the same-pinned alias for control and attachments");
                await Wire.Write(recovered.Control, new Packet("ping-v2", 1), ct);
                while (await Wire.Read(recovered.Control, ct) is not { Kind: "pong-v2", Sequence: 1 }) { }
                if (interruptedUpload is not null && !sameSessionFileRecovery)
                {
                    if (!recovered.SupportsFileResume || recovered.FileScope != viewer.FileScope || recovered.FileUsesQuic)
                        throw new IOException("TCP Relay reconnect did not preserve the authorized file scope");
                    await using var replacementFiles = new FileTransferClient(recovered.Data, ct, supportsResume: true);
                    await replacementFiles.Upload("resumed.bin", interruptedUpload, false, ct, resume: resume);
                    await using var written = File.OpenRead(Path.Combine(root, "resumed.bin"));
                    if (resume.LastStartOffset <= 0 || resume.LastStartOffset >= interruptedUpload.Length ||
                        !(await SHA256.HashDataAsync(written, ct)).SequenceEqual(SHA256.HashData(interruptedPayload!)))
                        throw new IOException("TCP Relay did not resume the partial upload with a matching SHA-256");
                    string previousPath = viewer.FileUsesQuic ? "QUIC" : viewer.FileUsesDirectTcp ? "direct TCP" : "Relay";
                    Console.WriteLine($"PASS interrupted {previousPath} upload resumes via TCP Relay at byte {resume.LastStartOffset} with matching SHA-256");
                }
                Console.WriteLine("PASS simulated route loss rebuilds a fresh Relay group with the same pinned Host and reconnect-only device proof");
            }
            await Send("STOP");
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new IOException(await errors);
            if (ice?.InterruptHostProbe == true && !hostIceCancelled &&
                !(await process.StandardOutput.ReadToEndAsync(ct)).Contains("ice_recovery_probe result=network-changed", StringComparison.Ordinal))
                throw new IOException("Host did not observe the injected ICE network change");
            if (ice is { BackgroundRecovery: true })
                Console.WriteLine("ADAPTIVE_SAMPLE " + JsonSerializer.Serialize(new
                {
                    Scenario = ice.StartWithDirectTcp ? "direct-tcp-then-ice" : ice.InterruptHostProbe ? "network-change" : tcpReconnect ? "tcp-reconnect" : ice.ValidateRecovered is not null ?
                        (ice.CutUdp is null ? "background-upgrade-delay-loss" : "background-upgrade-delay") :
                        ice.ExpectUdp ? "background-upgrade" : ice.FailQuicAfterNomination ? "quic-attachment-failed" : "nomination-rejected",
                    ApprovalToFirstFrameMs = Stopwatch.GetElapsedTime(approvedAt, firstFrameAt).TotalMilliseconds,
                    FirstFrameToUpgradeMs = upgradeMs,
                    CutToFallbackMs = fallbackMs,
                    DirectCutToRelayMs = directToRelayMs,
                    RelayFrameToUpgradeMs = relayToUpgradeMs,
                    ViewerFallbackReason = viewerFallbackReason,
                    HostFallbackReason = hostFallbackReason,
                    RelayVideoBytesAtUpgrade = relayVideoBytesAtUpgrade,
                    RelayVideoBytesDuringUpgrade = relayVideoBytesDuringUpgrade
                }));
            Console.WriteLine("PASS real synthetic Windows Host through device ID and Relay: first approval, password/device proof, inner TLS, video, input, file, clipboard, audio, disconnect");
            if (ice is { BackgroundRecovery: false, StandbyUnavailable: false, SameSessionFileRecovery: false,
                    MoveControlToDirectTcp: false, DropDirectControlBinding: false, MeasureRelayControlBaseline: false,
                    ExpectLegacyControl: false }) Console.WriteLine(ice.ExpectUdp
                ? "PASS ICE-nominated peer carries certificate-pinned QUIC video with " + (viewer.ControlUsesQuic ? "QUIC" : "Relay") + " control"
                : "PASS ICE nomination timeout falls back to Relay video within the same approved session");
        }
        finally
        {
            await StopBridge();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            _ = await errors;
        }

        async Task StopBridge()
        {
            if (bridgeStop is null) return;
            await bridgeStop.CancelAsync();
            try { if (bridge is not null) await bridge; }
            finally { bridgeStop.Dispose(); bridgeStop = null; bridge = null; }
        }

        async Task<JsonElement> Event(string kind, bool rejectApproval = false)
        {
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (line.Contains("test_display_input generation=", StringComparison.Ordinal)) inputReachedHost = true;
                if (line.Contains("test_input_cleanup before=2 after=0", StringComparison.Ordinal)) heldInputsReleased = true;
                if (line.Contains("test_control_handoff_release before=2 after=0", StringComparison.Ordinal)) handoffReleased = true;
                if (line.Contains("ice_recovery_probe result=network-changed", StringComparison.Ordinal)) hostIceCancelled = true;
                if (line.StartsWith("session_end worker=", StringComparison.Ordinal)) hostSessionEnd = line;
                if (line.StartsWith("direct_control_migration result=disabled ", StringComparison.Ordinal)) migrationDisabledByHost = true;
                if (line.StartsWith("session_cleanup native_live_resources=", StringComparison.Ordinal))
                    nativeResourcesReleased = line.StartsWith("session_cleanup native_live_resources=0 ", StringComparison.Ordinal);
                if (line.StartsWith("backend=", StringComparison.Ordinal) && line.Contains(" hardware_encode=", StringComparison.Ordinal))
                    hardwareVideoEncoder = line.Contains(" hardware_encode=True ", StringComparison.OrdinalIgnoreCase);
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[9..]);
                string? actual = json.RootElement.GetProperty("type").GetString();
                if (rejectApproval && actual == "approval-request") throw new IOException("Inner certificate mismatch reached Host consent");
                if (actual == kind) return json.RootElement.Clone();
            }
            throw new IOException("Host did not publish the expected fixture event");
        }

        HostResourceSample ReadHostResources()
        {
            process.Refresh();
            return new(process.TotalProcessorTime.TotalMilliseconds, process.WorkingSet64, process.PrivateMemorySize64,
                process.HandleCount, process.Threads.Count);
        }

        Dictionary<TcpState, int> ReadHostTcpStates() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
            .Where(connection => connection.LocalEndPoint.Equals(endpoint))
            .GroupBy(connection => connection.State)
            .ToDictionary(group => group.Key, group => group.Count());

        async Task Send(string command)
        {
            await process.StandardInput.WriteLineAsync(command.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
        }
    }
}