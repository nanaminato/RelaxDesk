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
    bool FailQuicAfterNomination = false, string? PathScenario = null);

internal static partial class DeviceRelayChecks
{
    internal static (int Requests, int Confirmations)[]? AttachmentLoss { get; set; }
    internal static string? NatMode { get; set; }
    internal static RelayNat? Nat { get; set; }
    internal static Action<long>? CutRelayMapping { get; set; }
    internal static bool EmptyIceBeforeRelay { get; set; }
    internal static Func<int, X509Certificate2, IQuicDatagrams>? RelayQuicConnect { get; set; }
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

    public static async Task RunContainer(string origin, string certificate, string? hostPath, TimeSpan? soakDuration = null,
        int? capacitySessions = null)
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
        var settings = new DeviceDirectorySettings(server, identity.ServerId, serverPin ?? throw new IOException("Missing Relay TLS fingerprint"));
        if (capacitySessions is int sessions)
        {
            await RunCapacity(settings, Handler, sessions, (int)soakDuration!.Value.TotalSeconds, ct.Token);
            return;
        }
        var folder = Directory.CreateTempSubdirectory("relaxdesk-relay-container-");
        try { await Run(settings, Handler,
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
        if (ice?.PathScenario is not null)
        {
            await VerifyRealHost(hostPath!, folder, settings, handler, sockets, wire, directory, ct, ice, relayOnly);
            return;
        }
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
                var controlMs = new List<double>(2);
                var started = Stopwatch.GetTimestamp();
                var (bytes, transferMs) = await VerifyConcurrentGroups(EchoControl);
                double waveMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                validatedPayloadBytes += bytes;
                waves++;
                Console.WriteLine("RELAY_WAVE " + JsonSerializer.Serialize(new { waves, bytes, transferMs, waveMs, controlMs }));

                // Sample the persistent inner TLS session while each pair of other sessions is exchanging data.
                async Task EchoControl()
                {
                    marker[0]++;
                    var sent = Stopwatch.GetTimestamp();
                    await endToEndViewer.WriteAsync(marker.AsMemory(), ct);
                    await endToEndHost.ReadExactlyAsync(loaded.AsMemory(0, 1), ct);
                    await endToEndHost.WriteAsync(loaded.AsMemory(0, 1), ct);
                    await endToEndViewer.ReadExactlyAsync(loaded.AsMemory(0, 1), ct);
                    if (loaded[0] != marker[0]) throw new IOException("Relay changed the soak control marker");
                    controlMs.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
                }

                if (elapsed.Elapsed >= nextSample)
                {
                    SampleProcess();
                    nextSample = elapsed.Elapsed + TimeSpan.FromSeconds(10);
                }
                if (elapsed.Elapsed < duration) await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            while (elapsed.Elapsed < duration);
            elapsed.Stop();
            SampleProcess();
            Console.WriteLine("RELAY_TOTAL " + JsonSerializer.Serialize(new
            {
                waves, validatedPayloadBytes, seconds = elapsed.Elapsed.TotalSeconds,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString()
            }));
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
            // Let the shared loopback HTTP rate window from the replay/denial
            // checks above expire before starting a timed sample.
            if (SampleMode is not null) await Task.Delay(1100, ct);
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

        async Task<(long Bytes, double TransferMs)> VerifyConcurrentGroups(Func<Task>? probe = null)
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

            double transferMs = 0;
            await ExchangePair(firstViewer, firstHost, secondHost, secondViewer);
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
            await ExchangePair(secondViewer, secondHost, replacementViewer, replacementHost);
            if (soakDuration is null)
                Console.WriteLine("PASS concurrent HTTPS/WSS Relay groups preserve payloads and recover capacity after one disconnects");
            return (4L * samples * payloadSize, transferMs);

            async Task ExchangePair(ClientWebSocket a, ClientWebSocket b, ClientWebSocket c, ClientWebSocket d)
            {
                // Count concurrent exchanges once in wall time, excluding setup, recovery and the pacing delay.
                async Task Transfer()
                {
                    var start = Stopwatch.GetTimestamp();
                    await Task.WhenAll(Exchange(a, b), Exchange(c, d));
                    transferMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                await Task.WhenAll(Transfer(), probe?.Invoke() ?? Task.CompletedTask);
            }

            async Task Exchange(ClientWebSocket sender, ClientWebSocket receiver)
            {
                byte[] sent = RandomNumberGenerator.GetBytes(payloadSize);
                byte[] received = new byte[sent.Length];
                for (int sample = 0; sample < samples; sample++)
                {
                    sent[0] = (byte)sample;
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
                try { candidates = await ApprovedCandidateQuery.Fetch(route, approved, AddressFamilyPreference.IPv4Only, ct); break; }
                catch (IOException) when (attempt < 5 && !ct.IsCancellationRequested) { await Task.Delay(100, ct); }
            }
            bool denied = false;
            if (!candidates.Contains(endpoint) || (await ApprovedCandidateQuery.Fetch(route, unknown,
                    AddressFamilyPreference.PreferIPv6, ct, denied: () => denied = true)).Length != 0 || !denied)
                throw new IOException("Relay candidate query ignored Host device authorization");
            var v6 = await ApprovedCandidateQuery.Fetch(route, approved, AddressFamilyPreference.IPv6Only, ct);
            if (v6.Any(e => e.AddressFamily != AddressFamily.InterNetworkV6))
                throw new IOException("IPv4 Relay introduced a forbidden IPv4 direct candidate");
            var substituted = route with { HostFingerprint = new string(fingerprint[0] == 'A' ? 'B' : 'A', 64) };
            try
            {
                await ApprovedCandidateQuery.Fetch(substituted, approved, AddressFamilyPreference.PreferIPv4, ct);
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
}
