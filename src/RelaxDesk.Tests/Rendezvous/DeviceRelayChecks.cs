using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core;

internal sealed record IceRelayFixture(Func<IIceVideoPath?> Open, Func<IPEndPoint, X509Certificate2, IQuicDatagrams> Connect,
    bool ExpectUdp, Action? CutUdp = null, bool RequestFile = false, bool ExpectQuicFile = false, bool RequestControl = false, bool ExpectQuicControl = false);

internal static class DeviceRelayChecks
{
    sealed class DownloadSink(byte[] expected) : IIncomingTransferFile
    {
        readonly MemoryStream received = new(expected.Length);
        public Task Write(long offset, byte[] data, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (offset != received.Length) throw new InvalidDataException("Download offset mismatch");
            received.Write(data);
            return Task.CompletedTask;
        }

        public Task Commit(string expectedHash, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var bytes = received.GetBuffer().AsSpan(0, checked((int)received.Length));
            if (!bytes.SequenceEqual(expected) || Convert.ToHexString(SHA256.HashData(bytes)) != expectedHash)
                throw new InvalidDataException("QUIC download payload or hash changed");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => received.DisposeAsync();
    }

    public static async Task RunContainer(string origin, string certificate, string? hostPath, TimeSpan? soakDuration = null)
    {
        using var cert = X509CertificateLoader.LoadCertificateFromFile(certificate);
        var server = new Uri(origin);
        if (server.Scheme != Uri.UriSchemeHttps || !IPAddress.TryParse(server.Host, out var address) || !IPAddress.IsLoopback(address))
            throw new ArgumentException("Container fixture requires loopback HTTPS");
        SocketsHttpHandler Handler() => new()
        {
            AllowAutoRedirect = false, SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { cert } }
            }
        };
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(60) + (soakDuration ?? TimeSpan.Zero));
        using var client = new HttpClient(Handler()) { BaseAddress = server };
        var identity = await client.GetFromJsonAsync<DeviceDirectoryServer>("/v1/directory", ct.Token)
            ?? throw new IOException("Container directory unavailable");
        var folder = Directory.CreateTempSubdirectory("relaxdesk-relay-container-");
        try { await Run(new(server, identity.ServerId), Handler, hostPath, folder.FullName, ct.Token, soakDuration: soakDuration, relayOnly: true); }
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
        using (var wrong = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath, new DeviceRelayRequest(Guid.NewGuid(), deviceId, viewerKey), ct))
            if (wrong.StatusCode != HttpStatusCode.NotFound) throw new IOException("Relay accepted the wrong namespace");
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
            if (received.Sequence != frame.Sequence || received.Timestamp100ns != frame.Timestamp100ns ||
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

        if (hostPath is not null) await VerifyRealHost(hostPath, folder, settings, handler, sockets, wire, directory, ct, ice, relayOnly);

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

    static async Task<string> CreateGroup(HttpClient wire, DeviceDirectorySettings settings, string deviceId, string viewerKey, CancellationToken ct)
    {
        using var response = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath, new DeviceRelayRequest(settings.ServerId, deviceId, viewerKey), ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DeviceRelaySession>(ct))!.Token;
    }

    static async Task VerifyRealHost(string hostPath, string folder, DeviceDirectorySettings settings,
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
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in new[] { Path.GetFullPath(hostPath), "--shell", "--file-root", root, "127.0.0.1",
            endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "test-clipboard-files" }) start.ArgumentList.Add(arg);
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        using var process = Process.Start(start) ?? throw new IOException("Could not start synthetic Windows Host");
        var errors = process.StandardError.ReadToEndAsync();
        CancellationTokenSource? bridgeStop = null;
        Task? bridge = null;
        bool inputReachedHost = false, heldInputsReleased = false;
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
                bridge = DeviceRelayHost.Run(directory, settings, endpoint, () => ECDsa.Create(privateKey), bridgeStop.Token, sockets);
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

            using var transport = new DeviceRelayTransport(route, handler(), sockets);
            using var viewer = new SessionClient { Transport = transport, Network = NetworkMode.Auto,
                RequestDirectTcp = !relayOnly && ice is not { ExpectUdp: false },
                OpenDeviceKey = () => ECDsa.Create(viewerKey.ExportParameters(true)), RequestClipboardRecovery = true,
                RequestVideoScaling = ice is null, RequestPointerSync = ice is null,
                OpenIceVideo = ice?.Open, RequestQuicFile = ice?.RequestFile == true, RequestQuicAttachments = ice?.RequestFile == true, RequestQuicControl = ice?.RequestControl == true,
                ConnectQuic = ice?.Connect ?? ((_, _) => throw new IOException("Relay attempted unnegotiated UDP")) };
            bool pinConfirmed = false;
            var connecting = viewer.ConnectWithPassword(route.DeviceId, 48200, "", user, password, (presented, _) =>
            {
                pinConfirmed = route.MatchesFingerprint(presented) && presented == fingerprint;
                return Task.FromResult(pinConfirmed);
            }, ct);
            var approval = await Event("approval-request");
            if (connecting.IsCompleted || !pinConfirmed) throw new IOException("Relay session skipped Host approval or fingerprint confirmation");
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
            var frame = await viewer.Video.Read(ct);
            if (frame.Data.Length == 0 || viewer.Video.TransportName != (ice?.ExpectUdp == true ? "UDP" : "TCP/TLS") || viewer.UsesDirectTcpVideo != (ice is null && !relayOnly) ||
                viewer.UsesIceVideo != (ice?.ExpectUdp == true) || ice is { ExpectUdp: false } && viewer.VideoFallback != "ice-direct-unavailable" ||
                viewer.ControlUsesQuic != (ice?.ExpectQuicControl == true) || viewer.FileUsesQuic != (ice?.ExpectQuicFile == true) || viewer.AudioUsesQuic != (ice?.ExpectQuicFile == true) || viewer.ClipboardUsesQuic != (ice?.ExpectQuicFile == true) ||
                !viewer.Features.SequenceEqual(SessionCapabilities.All))
                throw new IOException($"Unexpected Relay session: video={viewer.Video.TransportName}, fallback={viewer.VideoFallback}, ICE={viewer.UsesIceVideo}, " +
                    $"QUIC control={viewer.ControlUsesQuic}, file={viewer.FileUsesQuic}, audio={viewer.AudioUsesQuic}, clipboard={viewer.ClipboardUsesQuic}, " +
                    $"features={string.Join(',', viewer.Features)}");
            await Wire.Write(viewer.Control, new Packet("display-ready-v2", 1, DisplayGeneration: frame.DisplayGeneration), ct);
            await Wire.Write(viewer.Control, InputProtocol.Encode(new("move"), 2, frame.DisplayGeneration), ct);
            await Wire.Write(viewer.Control, new Packet("ping-v2", 3), ct);
            while ((await Wire.Read(viewer.Control, ct)).Kind != "pong-v2") { }
            NetworkMode replacementNetwork = NetworkMode.Tcp;
            async Task CutUdpAndRecover()
            {
                if (ice?.CutUdp is not { } cutUdp) return;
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
                    recovered.Codec == MediaCodec.H264 && !recovered.KeyFrame)
                    throw new IOException("Established P2P video did not recover on Relay");
                Console.WriteLine("PASS loss of the nominated UDP path switches to Relay in the same approved session");
            }

            var audio = await AudioProtocol.Read(viewer.AudioData ?? throw new IOException("Audio stream is missing"), ct);
            if (audio.Data.Length == 0) throw new IOException("Audio is empty");
            var clipboard = await ClipboardContentWire.Read(viewer.ClipboardData!, ct);
            if (clipboard.Update.Content.Files is null) throw new IOException("Host clipboard offer was missing");
            if (ice?.RequestFile == true) Console.WriteLine(viewer.AudioUsesQuic
                ? "PASS production QUIC audio and clipboard alongside video"
                : "PASS audio and clipboard attach through Relay when QUIC stream open fails");
            await using var files = new FileTransferClient(viewer.Data!, ct, maximumBytesPerSecond: 512 * 1024,
                supportsResume: viewer.SupportsFileResume);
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
                await Wire.Write(viewer.Control, new Packet("ping-v2", 4), controlDeadline.Token);
                while ((await Wire.Read(viewer.Control, controlDeadline.Token)) is not { Kind: "pong-v2", Sequence: 4 }) { }
                if (viewer.FileUsesQuic && (await viewer.Video.Read(controlDeadline.Token)).Data.Length == 0)
                    throw new IOException("Video did not deliver a frame during the QUIC upload");
                if (transferring.IsCompleted) throw new IOException("Control was checked only after the file completed");
                await transferring;
                if (!(await File.ReadAllBytesAsync(Path.Combine(root, "uploaded.bin"), ct)).SequenceEqual(payload))
                    throw new IOException("Relay file payload changed");
                Console.WriteLine(viewer.FileUsesQuic
                    ? "PASS production QUIC file upload with concurrent " + (viewer.ControlUsesQuic ? "QUIC" : "Relay") + " control pong and video"
                    : "PASS Relay control pong within one second during a paced file upload");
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
            if (viewer.ControlUsesQuic)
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
            byte[]? interruptedPayload = viewer.ControlUsesQuic ? RandomNumberGenerator.GetBytes(6 * 1024 * 1024) : null;
            using var interruptedUpload = interruptedPayload is null ? null : new MemoryStream(interruptedPayload);
            if (interruptedUpload is not null)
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
            else await CutUdpAndRecover();
            if (ice is null)
            {
                if (!viewer.SupportsVideoScaling || viewer.VideoSettings is not { } current)
                    throw new IOException("Host did not negotiate scaling for the Relay fixture");
                var request = current with { MaximumHeight = 720 };
                await Wire.Write(viewer.Control, new Packet("video-settings-v2", 5,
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
                while (state.Kind != "video-settings-state-v2");
                if (state.VideoSettings != request with { Generation = scaledFrame.VideoGeneration })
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
            }
            await StopBridge();
            viewer.Dispose();
            await Event("session-ended");
            if (!inputReachedHost) throw new IOException("Synthetic Host did not accept the remote input through Relay");
            if (ice?.ExpectQuicControl == true)
            {
                if (!heldInputsReleased) throw new IOException("Host did not release the held key and button before reconnecting");
                Console.WriteLine("PASS Host released held keyboard and mouse input before Relay reconnect");
            }
            await Event("listening");
            await StartBridge();
            using (var newTransport = new DeviceRelayTransport(route, handler(), sockets))
            using (var recovered = new SessionClient { Transport = newTransport, Network = replacementNetwork,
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
                if (recovered.UsesDirectTcpVideo || recovered.Video.TransportName != "TCP/TLS" || (await recovered.Video.Read(ct)).Data.Length == 0)
                    throw new IOException("Replacement Relay route did not resume video");
                if (recovered.ControlUsesQuic || recovered.Data is null || recovered.ClipboardData is null || recovered.AudioData is null)
                    throw new IOException("Replacement Relay route did not reattach all permitted channels");
                await Wire.Write(recovered.Control, new Packet("ping-v2", 1), ct);
                while (await Wire.Read(recovered.Control, ct) is not { Kind: "pong-v2", Sequence: 1 }) { }
                if (interruptedUpload is not null)
                {
                    if (!recovered.SupportsFileResume || recovered.FileScope != viewer.FileScope || recovered.FileUsesQuic)
                        throw new IOException("TCP Relay reconnect did not preserve the authorized file scope");
                    await using var replacementFiles = new FileTransferClient(recovered.Data, ct, supportsResume: true);
                    await replacementFiles.Upload("resumed.bin", interruptedUpload, false, ct, resume: resume);
                    if (resume.LastStartOffset <= 0 || resume.LastStartOffset >= interruptedUpload.Length ||
                        !(await File.ReadAllBytesAsync(Path.Combine(root, "resumed.bin"), ct)).SequenceEqual(interruptedPayload!))
                        throw new IOException("TCP Relay did not resume the partial QUIC upload with matching bytes");
                    Console.WriteLine($"PASS interrupted QUIC upload resumes via TCP Relay at byte {resume.LastStartOffset}");
                }
                Console.WriteLine("PASS simulated route loss rebuilds a fresh Relay group with the same pinned Host and reconnect-only device proof");
            }
            await Send("STOP");
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new IOException(await errors);
            Console.WriteLine("PASS real synthetic Windows Host through device ID and Relay: first approval, password/device proof, inner TLS, video, input, file, clipboard, audio, disconnect");
            if (ice is not null) Console.WriteLine(ice.ExpectUdp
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
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[9..]);
                string? actual = json.RootElement.GetProperty("type").GetString();
                if (rejectApproval && actual == "approval-request") throw new IOException("Inner certificate mismatch reached Host consent");
                if (actual == kind) return json.RootElement.Clone();
            }
            throw new IOException("Host did not publish the expected fixture event");
        }

        async Task Send(string command)
        {
            await process.StandardInput.WriteLineAsync(command.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
        }
    }
}
