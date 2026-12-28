using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Media;
using RelaxDesk.Host.Verification;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Host.Session;

internal static class HostConnection
{
    public static async Task Run(TcpListener listener, TcpClient client, HostMediaIdentity identity, string token,
        string backend, string? selectedFileRoot, ShellBridge.Session? shell, CancellationToken stop,FileTransferResumeStore? fileResumes=null,string? selectedDisplay=null,
        PasswordVerifier? verifier = null)
    {
        var cert = identity.Certificate;
        bool synthetic = backend.StartsWith("test-", StringComparison.Ordinal);
        if (!synthetic || client.Client.LocalEndPoint is not System.Net.IPEndPoint endpoint ||
            !System.Net.IPAddress.IsLoopback(endpoint.Address))
            throw new InvalidOperationException("The fixture handshake requires a loopback test backend.");
        Packet hello;
        string? association;
        using var tls = new SslStream(client.GetStream(), false);
        using (var auth = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            auth.CancelAfter(TimeSpan.FromSeconds(30));
            association = await Core.Rendezvous.RelayControlClaims.ReadPrefix(client, auth.Token);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, auth.Token);
            hello = await Wire.Read(tls, auth.Token, 16 * 1024);
            if (hello.VideoVersion != VideoSettingsProtocol.Version &&
                (FullControlProtocol.IsRequest(hello.Kind) || hello.Kind == FullControlProtocol.PasswordRequest))
            {
                if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data);
                await Wire.Write(tls, new(FullControlProtocol.UpdateRequired), auth.Token);
                return;
            }
            if ((FullControlProtocol.IsRequest(hello.Kind) || hello.Kind == FullControlProtocol.PasswordRequest) &&
                hello.AddressFamilyPreference is not ("preferIPv6" or "preferIPv4" or "ipv6Only" or "ipv4Only"))
            {
                if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data);
                await Wire.Write(tls, new(FullControlProtocol.InvalidAddressPolicy), auth.Token);
                return;
            }
            if (verifier is not null)
            {
                bool allowed;
                try
                {
                    allowed = hello.Kind == FullControlProtocol.PasswordRequest &&
                        hello.InputVersion == InputProtocol.Version && hello.DeviceKey is not null &&
                        verifier.Verify(hello.Text, hello.Data);
                }
                finally { if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data); }
                if (!allowed)
                {
                    await Wire.Write(tls, new(FullControlProtocol.PasswordRejected), auth.Token);
                    return;
                }
                hello = hello with { Data = null, Text = null };
            }
            else if (!synthetic || !FullControlProtocol.IsRequest(hello.Kind))
                throw new AuthenticationException("Invalid connection request");
            else if (hello.Kind == FullControlProtocol.Request)
            {
                if (hello.Text is not { Length: 32 } || !hello.Text.All(char.IsAsciiHexDigit) || hello.Capabilities is not { Length: > 0 and <= 3 } || hello.Capabilities.Any(c => c is not ("h264" or "deflate" or "h264-444"))) throw new AuthenticationException("Invalid consent request");
                if (shell is null) Console.WriteLine($"Viewer {client.Client.RemoteEndPoint} requests a desktop session via IP/port approval. First-contact identity is not independently verified. Type APPROVE only if you expect this connection:");
            }
            else if (hello.Kind != FullControlProtocol.PinnedRequest || hello.Text is null || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(hello.Text), System.Text.Encoding.UTF8.GetBytes(token))) throw new AuthenticationException("Pairing rejected");
        }
        if (shell is null && hello.Kind != FullControlProtocol.Request) Console.WriteLine($"Viewer {client.Client.RemoteEndPoint} requests a desktop session. Type APPROVE to allow this session:");
        string[] requestedFeatures = ValidateRequest(hello);
        // Synthetic endpoints have a fixed catalog and must reject an invalid
        // selected identity before consent, just as production checks its desktop.
        if (synthetic && selectedDisplay is not null)
            _ = new HostDisplaySession(null, selectedDisplay, hello.DisplayVersion);
        bool canVerifyDevice = hello.InputVersion == InputProtocol.Version && (shell is not null || synthetic);
        string? deviceFingerprint = canVerifyDevice && hello.DeviceKey is not null
            ? await VerifyDeviceIdentity(tls, cert, hello.DeviceKey, stop) : null;
        bool authorizedHandshake = deviceFingerprint is not null || verifier is null && synthetic && hello.DeviceKey is null;
        if (verifier is not null && authorizedHandshake)
        {
            if (!synthetic)
            {
                WindowsInputPrivilege.EnsureHostProcess();
                WindowsSessionAccess.EnsureAllowed();
                selectedDisplay = new WindowsDisplaySelection(selectedDisplay).Device;
            }
        }
        string? approval = authorizedHandshake
            ? await RequestConsent(client, shell, requestedFeatures, verifier is null && deviceFingerprint is not null, deviceFingerprint, stop, verifier is not null, verifier is not null && hello.ReconnectOnly, hello.ClientPlatform)
            : null;
        if (!authorizedHandshake || approval is null || approval != "APPROVE")
        {
            if (shell is not null) ShellBridge.Emit("denied", sessionId: shell.Id);
            using var denied = CancellationTokenSource.CreateLinkedTokenSource(stop);
            denied.CancelAfter(TimeSpan.FromSeconds(2));
            await Wire.Write(tls, new("denied-v2"), denied.Token);
            return;
        }
        string? fixtureDeadline = backend == "test-displays"
            ? Environment.GetEnvironmentVariable("RELAXDESK_TEST_SESSION_DEADLINE") : null;
        TimeSpan? fixtureIdle = fixtureDeadline is "idle" or "maximum" ? TimeSpan.FromSeconds(2) : null;
        TimeSpan? fixtureMaximum = fixtureDeadline == "maximum" ? TimeSpan.FromSeconds(6) : null;
        using var lifetime = new HostSessionDeadline(stop, CancellationToken.None, fixtureMaximum, fixtureIdle);
        await RunApproved(listener, client, tls, identity, hello, backend, selectedFileRoot, shell, lifetime.Token, fileResumes, selectedDisplay,
            deviceFingerprint: deviceFingerprint, commitAdmission: () => { shell?.BindRelay(association, client); lifetime.Start(); return null; },
            sessionDeadline: lifetime);
    }

    internal static string[] ValidateRequest(Packet hello)
    {
        FullControlProtocol.RequireCurrent(hello);
        if(hello.AudioTicket is not null||hello.ClipboardTicket is not null||hello.Input is not null||hello.InputVersion is not (0 or InputProtocol.Version))throw new AuthenticationException("Invalid input negotiation request");
        if(!DisplayProtocol.Supported(hello.DisplayVersion)||hello.DisplayVersion!=0&&hello.InputVersion!=InputProtocol.Version||hello.DisplayState is not null||hello.DisplayId is not null||hello.DisplayGeneration!=0)throw new AuthenticationException("Invalid display negotiation request");
        var requestedFeatures = SessionCapabilities.Validate(hello.Features);
        if (!VideoSettingsProtocol.Supported(hello.VideoVersion) ||
            hello.VideoVersion == 0 && hello.VideoSettings is not null || hello.VideoLimits != VideoPolicyLimits.None ||
            !VideoSettingsProtocol.ValidInitialRequest(hello.VideoSettings, hello.VideoScaling == true))
            throw new AuthenticationException("Invalid video configuration request");
        if (hello.EncoderStatus is not null) throw new AuthenticationException("Unexpected video encoder status");
        if (hello.VideoProfile is { } videoProfile && (!videoProfile.IsValid || hello.Capabilities?.Contains("h264") != true))
            throw new AuthenticationException("Invalid video profile request");
        int chromaSixThreadMarkers = hello.Capabilities?.Count(value => value == MediaProtocol.H264444SixThreads) ?? 0;
        if (chromaSixThreadMarkers > 1 || chromaSixThreadMarkers == 1 && !hello.Capabilities!.Contains("h264-444"))
            throw new AuthenticationException("Invalid H.264 4:4:4 thread offer");
        int chromaGopMarkers = hello.Capabilities?.Count(value => value == MediaProtocol.H264444ShortGop) ?? 0;
        if (chromaGopMarkers > 1 || chromaGopMarkers == 1 &&
            (hello.Network != NetworkMode.Tcp || !hello.Capabilities!.Contains("h264-444")))
            throw new AuthenticationException("Invalid H.264 4:4:4 short GOP offer");
        if(hello.FileScope is not null||hello.FileResume&&!requestedFeatures.Contains(SessionCapabilities.FileTransfer))throw new AuthenticationException("Invalid file resume request");
        if (hello.QuicPort != 0 || hello.QuicTicket is not null || hello.QuicSend is not null ||
            hello.Network is not (null or NetworkMode.Auto or NetworkMode.Tcp or NetworkMode.Udp))
            throw new AuthenticationException("Invalid network mode request");
        if (hello.QueryVideoQueue is not null || hello.VideoQueue is not null)
            throw new AuthenticationException("Unexpected video queue statistics on session request");
        if (hello.QuicRecovery is not null && (hello.QuicRecovery != true || hello.Network != NetworkMode.Auto))
            throw new AuthenticationException("Invalid QUIC recovery capability");
        if (hello.IceVideo is not null && (hello.IceVideo != true || hello.Network != NetworkMode.Auto || hello.QuicRecovery is not null))
            throw new AuthenticationException("Invalid ICE video capability");
        if (hello.DirectTcp is not null && (hello.DirectTcp != true || hello.ReconnectOnly || hello.Network is NetworkMode.Tcp or NetworkMode.Udp))
            throw new AuthenticationException("Invalid direct TCP capability");
        if (hello.QuicFile is not null && (hello.QuicFile != true ||
            hello.Network is not (NetworkMode.Auto or NetworkMode.Udp) || !requestedFeatures.Contains(SessionCapabilities.FileTransfer)))
            throw new AuthenticationException("Invalid QUIC file capability");
        if (hello.QuicControl is not null && (hello.QuicControl != true || hello.Network != NetworkMode.Auto))
            throw new AuthenticationException("Invalid QUIC control capability");
        if (hello.VideoScaling is not null && (hello.VideoScaling != true ||
            hello.VideoVersion != VideoSettingsProtocol.Version || hello.DisplayVersion != DisplayProtocol.TopologyVersion))
            throw new AuthenticationException("Invalid video scaling capability");
        if (hello.QuicAttachments is not null && (hello.QuicAttachments != true || hello.Network is not (NetworkMode.Auto or NetworkMode.Udp)))
            throw new AuthenticationException("Invalid QUIC attachment capability");
        if (hello.ClipboardPull is not null && (hello.ClipboardPull != "v1" || !requestedFeatures.Contains(SessionCapabilities.ClipboardFiles)))
            throw new AuthenticationException("Invalid clipboard pull capability");
        if (hello.ClipboardImagePull is not null && (hello.ClipboardImagePull != true || !requestedFeatures.Contains(SessionCapabilities.ClipboardImage)))
            throw new AuthenticationException("Invalid clipboard image pull offer");
        if (hello.ClipboardRecovery is not null && (hello.ClipboardRecovery != true || !SessionCapabilities.RichClipboard(requestedFeatures)))
            throw new AuthenticationException("Invalid clipboard recovery capability");
        if (hello.MicrophoneUnavailable is not null || hello.MicrophoneFormat is not (null or MicrophoneProtocol.Format))
            throw new AuthenticationException("Invalid microphone capability offer");
        if (hello.PointerBrotli is not null && hello.PointerBrotli != true)
            throw new AuthenticationException("Invalid pointer compression request");
        if (hello.Pointer is not null || hello.PointerSync is not null && hello.PointerSync != true)
            throw new AuthenticationException("Invalid pointer sync request");
        return requestedFeatures;
    }

    internal static async Task RunApproved(TcpListener listener, TcpClient client, SslStream tls, HostMediaIdentity identity,
        Packet hello, string backend, string? selectedFileRoot, ShellBridge.Session? shell, CancellationToken stop,
        FileTransferResumeStore? fileResumes, string? selectedDisplay, AttachmentRouter? attachments = null,
        SingleSessionAdmission.Lease? lease = null, SingleSessionAdmission? admission = null,
        AdminInputConnection? lockedWorker = null, WindowsDisplaySelection? lockedDisplay = null,
        Func<string?>? commitAdmission = null, bool splitStack = false, string? deviceFingerprint = null,
        HostMicrophoneDriver? microphoneDriver = null, HostSessionDeadline? sessionDeadline = null,
        bool chromaShortGopFixture = false, string? expectedDisplayIdentity = null)
    {
        bool synthetic = backend.StartsWith("test-", StringComparison.Ordinal);
        await using var elevated = lockedWorker ?? (synthetic && hello.DeviceKey is not null && backend is ("test-admin-lifecycle" or "test-admin-worker-loss")
                ? await AdminInputFixture.Start(backend == "test-admin-worker-loss", stop)
                : !synthetic && Environment.GetEnvironmentVariable("RELAXDESK_SERVICE_INPUT") == "1"
                    ? await StartServiceInput() : null);
        async Task<AdminInputConnection> StartServiceInput()
        {
            if (hello.InputVersion != InputProtocol.Version) throw new IOException("Service input requires current input protocol.");
            WindowsInputPrivilege.EnsureOrdinaryProcess();
            WindowsSessionAccess.EnsureAllowed();
            string device = new WindowsDisplaySelection(selectedDisplay).Device;
            try
            {
                var worker = await AdminInputLauncher.StartService(Guid.NewGuid(), device, stop);
                HostSessionLog.Write("input_route=service-system-worker");
                return worker;
            }
            catch (Exception error)
            {
                HostSessionLog.Write($"service_input_start_failed type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await AdmissionFeedback.FromRequest(tls, hello).Reject(FullControlProtocol.InputUnavailable, deadline.Token);
                throw;
            }
        }
        if (!synthetic && elevated is null) HostSessionLog.Write("input_route=ordinary-user");
        if (shell is not null && attachments is null) ShellBridge.Emit("approved", sessionId: shell.Id);
        if(selectedFileRoot is null && lockedWorker is null)
        {
            selectedFileRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"RelaxDesk","Transfers");
            Directory.CreateDirectory(selectedFileRoot);_ = new WindowsFileRoot(selectedFileRoot);
        }
        var availableFeatures=lockedWorker is null ? SessionCapabilities.All : [];
        await VideoHostSession.Run(listener, client, tls, identity, hello, backend, stop,
            availableFeatures, selectedFileRoot,fileResumes,selectedDisplay,elevated,shell?.Id,attachments,lease,admission,
            lockedDisplay: lockedDisplay, shellSession: shell, commitAdmission: commitAdmission, splitStack: splitStack,
            deviceFingerprint: deviceFingerprint, microphoneDriver: microphoneDriver, sessionDeadline: sessionDeadline,
            chromaShortGopFixture: chromaShortGopFixture, expectedDisplayIdentity: expectedDisplayIdentity);
    }

    internal static async Task<string> VerifyDeviceIdentity(SslStream tls, X509Certificate2 certificate, string publicKey,
        CancellationToken stop, bool candidateQuery = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var key = DeviceIdentity.Import(publicKey);
            byte[] challenge = RandomNumberGenerator.GetBytes(32);
            string challengeKind = candidateQuery ? ApprovedCandidateQuery.ChallengeKind : FullControlProtocol.DeviceChallenge;
            string proofKind = candidateQuery ? ApprovedCandidateQuery.ProofKind : FullControlProtocol.DeviceProof;
            await Wire.Write(tls, new(challengeKind, Data: challenge), deadline.Token);
            var proof = await Wire.Read(tls, deadline.Token, 2048);
            string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (proof.Data is not { Length: 64 } signature || proof != new Packet(proofKind, Data: signature) ||
                !(candidateQuery ? DeviceIdentity.VerifyCandidateQuery(key, challenge, fingerprint, signature) :
                    DeviceIdentity.Verify(key, challenge, fingerprint, signature)))
                throw new AuthenticationException("Device proof rejected");
            return DeviceIdentity.Fingerprint(key);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        { throw new AuthenticationException("Invalid device credentials", error); }
    }

    internal static async Task<string?> RequestConsent(TcpClient client, ShellBridge.Session? shell, string[] features, bool fullControl,
        string? deviceFingerprint, CancellationToken stop, bool passwordLogin = false, bool reconnectOnly = false, string? clientPlatform = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        if (shell is null && deviceFingerprint is not null) Console.WriteLine($"Device SHA256: {deviceFingerprint}");
        Task<string?> decision = shell is null ? Console.In.ReadLineAsync(deadline.Token).AsTask() : ReadShell();
        async Task<string?> ReadShell()
        {
            var decision = await shell!.Request(client.Client.RemoteEndPoint?.ToString() ?? "unknown", features, fullControl, deviceFingerprint, deadline.Token, passwordLogin, reconnectOnly, clientPlatform is "Windows" or "Android" ? clientPlatform : null);
            return decision==ConsentDecision.Deny?"DENY":"APPROVE";
        }
        async Task WatchPeer()
        {
            while (true)
            {
                await Task.Delay(200, deadline.Token);
                // No application/TLS messages are expected before local consent.
                // Read readiness also detects a FIN or TLS close notification.
                if (client.Client.Poll(0, SelectMode.SelectRead)) throw new IOException("Peer left or sent data before consent");
            }
        }
        Task peer = WatchPeer();
        try
        {
            Task first = await Task.WhenAny(decision, peer);
            if (first == peer) await peer;
            return await decision;
        }
        finally
        {
            deadline.Cancel();
            try { await peer; } catch (Exception error) when (error is IOException or OperationCanceledException or SocketException) { }
            try { await decision; } catch (OperationCanceledException) { }
        }
    }
}
