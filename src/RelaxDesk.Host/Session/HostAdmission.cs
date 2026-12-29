using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Session.Rdp;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Host.Session;

internal sealed class HostAdmission(HostMediaIdentity identity, ShellBridge shell, PasswordVerifier password,
    string backend, string? fileRoot, FileTransferResumeStore? resumes, string? display, CancellationToken stop,
    DeviceTrustStore? trustStore = null, TimeSpan? maximumSessionDuration = null, TimeSpan? idleSessionDuration = null,
    WindowsTotpPolicyStore? totpPolicyStore = null, bool chromaShortGopFixture = false, string? expectedDisplayIdentity = null)
{
    private readonly AttachmentRouter _attachments = new();
    private readonly SingleSessionAdmission _sessions = new();
    private readonly AdmissionRateLimits _limits = new();
    private readonly DeviceTrustStore _trust = trustStore ?? DeviceTrustStore.CurrentUser();
    private readonly WindowsTotpPolicyStore _totpPolicy = totpPolicyStore ?? new();
    private readonly TotpAttemptLimits _totpLimits = new(TimeProvider.System);
    private readonly SemaphoreSlim _totpInteractions = new(3);
    private const int IngressPerSource = 6;
    private readonly SemaphoreSlim _ingress = new(16);
    private readonly Dictionary<string, int> _ingressBySource = new();
    private readonly SemaphoreSlim _passwordWork = new(2);
    private readonly HashSet<Task> _workers = new();
    private readonly object _sync = new();
    private int _inputCleanupFailed;
    private string? _lockedDisplayIdentity;
    private IPEndPoint? _listeningEndpoint;
    private bool _splitStack;

    public async Task Run(IPAddress address, int port, bool automatic, CancellationTokenSource lifetime, IPAddress? allowedPeer = null)
    {
        if (display is not (null or "all"))
        {
            try
            {
                if (WindowsSessionAccess.Read().Denial is null)
                {
                    var output = WindowsDisplays.Enumerate(false, true);
                    var selected = Array.Find(output, item => item.Id.Equals(display, StringComparison.OrdinalIgnoreCase));
                    if (selected?.Identity is { } fingerprint && output.Count(item => item.Identity == fingerprint) == 1)
                        _lockedDisplayIdentity = fingerprint;
                }
            }
            catch (DisplayMetadataUnavailableException)
            {
                HostSessionLog.Write("locked_console_display_scope_unavailable");
            }
        }
        var listeners = HostListenAddress.StartListeners(address, port, automatic, 16);
        _splitStack = listeners.Length == 2;
        try
        {
            foreach (var listener in listeners)
                HostSessionLog.Write($"listener_started pid={Environment.ProcessId} family={listener.Server.AddressFamily} dual_mode={listener.Server.AddressFamily == AddressFamily.InterNetworkV6 && listener.Server.DualMode}");
            _listeningEndpoint = (IPEndPoint)listeners[0].LocalEndpoint;
            Listening();
            await Task.WhenAll(listeners.Select(Accept));
        }
        finally
        {
            foreach (var listener in listeners) listener.Dispose();
            HostSessionLog.Write($"listener_closed pid={Environment.ProcessId} host_cancelled={stop.IsCancellationRequested}");
            Task[] remaining;
            lock (_sync) remaining = _workers.ToArray();
            try { await Task.WhenAll(remaining); }
            catch (Exception e) when (Expected(e)) { }
        }

        async Task Accept(TcpListener listener)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var socket = await listener.AcceptTcpClientAsync(stop);
                    var peer = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address;
                    if (allowedPeer is not null && !allowedPeer.Equals(peer)) { socket.Dispose(); continue; }
                    var key = AdmissionRateLimits.AddressKey(peer);
                    if (!TryAcquireIngress(key)) { socket.Dispose(); continue; }
                    if (!_limits.Take("tls-ip", key, 60) || !_limits.Take("tls-global", "", 480))
                    { ReleaseIngress(key); socket.Dispose(); continue; }
                    var work = Handle(listener, socket, key);
                    lock (_sync) _workers.Add(work);
                    _ = work.ContinueWith(completed =>
                    {
                        if (completed.IsFaulted)
                            HostSessionLog.Write($"admission_worker_failure type={completed.Exception!.GetBaseException().GetType().Name}");
                        lock (_sync) _workers.Remove(completed);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
            catch
            {
                await lifetime.CancelAsync();
                throw;
            }
        }
    }

    private bool TryAcquireIngress(string key)
    {
        lock (_sync)
        {
            int current = _ingressBySource.GetValueOrDefault(key);
            if (current >= IngressPerSource || !_ingress.Wait(0)) return false;
            _ingressBySource[key] = current + 1;
            return true;
        }
    }

    private void ReleaseIngress(string key)
    {
        lock (_sync)
        {
            int remaining = _ingressBySource[key] - 1;
            if (remaining == 0) _ingressBySource.Remove(key);
            else _ingressBySource[key] = remaining;
            _ingress.Release();
        }
    }

    private void Listening() => ShellBridge.Emit("listening", _listeningEndpoint!.Address.ToString(),
        _listeningEndpoint.Port, serverFingerprint: identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256));

    private async Task Handle(TcpListener listener, TcpClient socket, string key)
    {
        using var diagnostic = DiagnosticCorrelation.Begin();
        string stage = "tls";
        bool routed = false;
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop);
        handshake.CancelAfter(TimeSpan.FromSeconds(8));
        SslStream? stream = null;
        try
        {
            string? association = await Core.Rendezvous.RelayControlClaims.ReadPrefix(socket, handshake.Token);
            stream = new SslStream(socket.GetStream(), false);
            socket.NoDelay = true;
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = identity.Certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, handshake.Token);
            // The first Viewer may have to check the Host certificate before sending login.
            handshake.CancelAfter(TimeSpan.FromSeconds(20));
            stage = "initial-packet";
            Packet hello = await Wire.Read(stream, handshake.Token, 16 * 1024);
            try
            {
                if (hello == HostStatusProtocol.Request)
                {
                    await Wire.Write(stream, HostStatusProtocol.Response, handshake.Token);
                    return;
                }

                if (hello.Kind == ApprovedCandidateQuery.RequestKind)
                {
                    stage = "approved-candidate-query";
                    handshake.CancelAfter(TimeSpan.FromSeconds(5));
                    await SendApprovedCandidates(listener, stream, hello, key, handshake.Token);
                    // Closing the local socket immediately can abort the relay pump
                    // before it forwards the last TLS record. The query client closes
                    // after reading its reply. Never process a second request here.
                    using var drain = CancellationTokenSource.CreateLinkedTokenSource(handshake.Token);
                    drain.CancelAfter(TimeSpan.FromMilliseconds(500));
                    try { _ = await stream.ReadAsync(new byte[1], drain.Token); }
                    catch (OperationCanceledException) when (drain.IsCancellationRequested) { }
                    return;
                }

                if (hello.Kind != FullControlProtocol.PasswordRequest)
                {
                    if (AttachmentRouter.IsAttachment(hello))
                        routed = _attachments.Route(new(socket, stream, hello));
                    else
                        await Status(stream, FullControlProtocol.UpdateRequired, handshake.Token);
                    return;
                }
                handshake.CancelAfter(TimeSpan.FromSeconds(8));
                stage = "password-admission";
                HostSessionLog.Write("admission_step=password-request-received");
                await Authenticate(listener, socket, stream, hello, key, handshake.Token, association);
            }
            finally
            {
                if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data);
            }
        }
        catch (Exception error) when (Expected(error))
        {
            if (error is WindowsSessionUnavailableException desktop)
                ShellBridge.Emit("desktop-unavailable", desktopReason: desktop.Reason);
            HostSessionLog.Write($"admission_closed stage={stage} type={error.GetType().Name} hresult=0x{error.HResult:X8}");
        }
        finally
        {
            try { if (!routed) { socket.Dispose(); stream?.Dispose(); } }
            finally { ReleaseIngress(key); }
        }
    }

    private async Task SendApprovedCandidates(TcpListener listener, SslStream stream, Packet request, string ip, CancellationToken cancellation)
    {
        if (request.DeviceKey is not { Length: > 0 and <= 512 } key ||
            !AddressPreference.TryParse(request.AddressFamilyPreference, out var preference) ||
            request != new Packet(ApprovedCandidateQuery.RequestKind, DeviceKey: key, AddressFamilyPreference: preference.WireName()) ||
            !_limits.Take("candidate-global", "", 60) || !_limits.Take("candidate-ip", ip, 12))
        {
            await Status(stream, ApprovedCandidateQuery.DeniedKind, cancellation);
            return;
        }
        string device = await HostConnection.VerifyDeviceIdentity(stream, identity.Certificate, key, cancellation, candidateQuery: true);
        if (!await Known(device))
        {
            await Status(stream, ApprovedCandidateQuery.DeniedKind, cancellation);
            return;
        }
        var listening = (IPEndPoint)listener.LocalEndpoint;
        bool dualMode = _splitStack || listening.AddressFamily == AddressFamily.InterNetworkV6 && listener.Server.DualMode;
        await DirectTcpCandidates.Send(stream, listening, dualMode, cancellation,
            Environment.GetEnvironmentVariable("RELAXDESK_PUBLIC_TCP_ENDPOINTS"), diagnostic: HostSessionLog.Write, preference: preference);
    }

    private async Task Authenticate(TcpListener listener, TcpClient socket, SslStream tls, Packet hello, string ip, CancellationToken handshake, string? association)
    {
        var feedback = AdmissionFeedback.FromRequest(tls, hello);
        if (!_limits.Take("auth-global", "", 120) || !_limits.Take("auth-ip", ip, 20))
        { await feedback.Reject("admission-rate-limited-v5", handshake); return; }
        if (hello.DeviceKey is not { Length: > 0 and <= 512 } key || hello.DeviceCredential is { Length: > 800 })
        { await feedback.Reject(FullControlProtocol.PasswordRejected, handshake); return; }

        if (hello.VideoVersion != VideoSettingsProtocol.Version)
        { await feedback.Reject(FullControlProtocol.UpdateRequired, handshake); return; }
        if (!AddressPreference.TryParse(hello.AddressFamilyPreference, out var preference) ||
            !AttachmentRouter.AllowsInbound(preference, socket))
        { await feedback.Reject(FullControlProtocol.InvalidAddressPolicy, handshake); return; }

        var features = HostConnection.ValidateRequest(hello);
        HostSessionLog.Write("admission_step=device-challenge");
        string device = await HostConnection.VerifyDeviceIdentity(tls, identity.Certificate, key, handshake);
        HostSessionLog.Write("admission_step=device-proof-verified");
        string ipFailure = "ip:" + ip, deviceFailure = "device:" + device;
        if (!_limits.CanVerifyPassword(ipFailure) || !_limits.CanVerifyPassword(deviceFailure) ||
            !_limits.Take("password-global", "", 60) || !_limits.Take("password-ip", ip, 10) ||
            !_limits.Take("password-device", device, 6) || !_passwordWork.Wait(0))
        { await feedback.Reject("admission-rate-limited-v5", handshake); return; }
        bool correct;
        try { correct = await Task.Run(() => password.Verify(hello.Text, hello.Data), handshake); }
        finally
        {
            _passwordWork.Release();
        }
        if (!correct)
        {
            if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data);
            _limits.PasswordFailed(ipFailure);
            _limits.PasswordFailed(deviceFailure);
            ShellBridge.Emit("access-rejected");
            await feedback.Reject(FullControlProtocol.PasswordRejected, handshake);
            return;
        }
        _limits.ClearPasswordFailures(deviceFailure);
        handshake.ThrowIfCancellationRequested();
        if (hello.Data is not null) CryptographicOperations.ZeroMemory(hello.Data);
        HostSessionLog.Write("admission_step=password-verified");
        var loginUser = hello.Text;
        string? platform = hello.ClientPlatform is "Windows" or "Android" ? hello.ClientPlatform : null;
        var source = HostListenAddress.Normalize(((IPEndPoint)socket.Client.RemoteEndPoint!).Address);
        string? sourceAddress = source.ToString();
        hello = hello with { Data = null, Text = null, DeviceKey = null };

        if (Volatile.Read(ref _inputCleanupFailed) != 0)
        { await feedback.Reject(FullControlProtocol.InputUnavailable, handshake); return; }
        var policy = _totpPolicy.ReadPolicy();
        // Ordinary trust only admits an available user desktop. Bind a machine grant
        // exclusively when this connection actually uses a privileged entry point.
        bool knownBeforeDecision = await Known(device);
        BootAccess? access = null;
        if (hello.SignInGrant is { } grant)
        {
            access = CurrentAccess();
            if (!knownBeforeDecision || !hello.ReconnectOnly || access?.Id != grant || !MachineAuthorizesHandoff(device, grant))
            { await feedback.Reject("denied-v2", handshake); return; }
            if (!ConsoleReadyForHandoff())
            { await feedback.Reject("admission-desktop-unavailable-v5", handshake); return; }
        }
        bool requiresTotp = !knownBeforeDecision && policy.Policy == DeviceAdmissionPolicy.TotpForNewDevices;
        HostSessionLog.Write($"admission_step=policy-evaluated known_device={knownBeforeDecision} totp_required={requiresTotp}");
        TotpAnswer? totpAnswer = null;
        if (requiresTotp)
        {
            if (hello.ReconnectOnly || (!knownBeforeDecision && _sessions.IsOccupied) || shell.IsDeviceRevoked(device))
            { await feedback.Reject(TotpExchange.Rejected, handshake); return; }
            if (!CanUseMachineAuthorizedDesktop(device) && !await CheckDesktop(feedback, handshake)) return;
            if (!_totpLimits.TryBegin(ip, loginUser!, device) || !_totpInteractions.Wait(0))
            { await feedback.Reject("admission-rate-limited-v5", handshake); return; }
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TotpExchange.Timeout);
                var challenge = TotpExchange.CreateChallenge();
                await Wire.Write(tls, challenge, deadline.Token);
                HostSessionLog.Write("admission_step=totp-challenge-sent");
                var response = await Wire.Read(tls, deadline.Token, TotpExchange.MaximumPacketBytes);
                totpAnswer = TotpExchange.ReadResponse(response, challenge.Data!);
                if (totpAnswer is null) return;
                deadline.Token.ThrowIfCancellationRequested();
                if (!_totpPolicy.VerifyAndConsume(policy, totpAnswer.Code) ||
                    shell.IsDeviceRevoked(device) || (knownBeforeDecision && !await Known(device)))
                {
                    HostSessionLog.Write($"totp_denied device={device}");
                    await feedback.Reject(TotpExchange.Rejected, deadline.Token);
                    return;
                }
                await Status(tls, TotpExchange.Accepted, deadline.Token);
                HostSessionLog.Write("admission_step=totp-accepted");
            }
            finally { _totpInteractions.Release(); }
        }
        bool needsLocalConsent = !knownBeforeDecision && !requiresTotp;
        if (knownBeforeDecision && !requiresTotp && !CanUseMachineAuthorizedDesktop(device) &&
            !await CheckDesktop(feedback, handshake)) return;
        using var pendingConsent = needsLocalConsent ? shell.BeginPendingConsent() : null;
        if (needsLocalConsent && (hello.ReconnectOnly || _sessions.IsOccupied || pendingConsent is null))
        { await feedback.Reject("admission-busy-v5", handshake); return; }
        if (pendingConsent is not null)
        {
            bool approved = false;
            try
            {
                if (!await CheckDesktop(feedback, handshake)) return;
                try
                {
                    approved = await HostConnection.RequestConsent(socket, pendingConsent, features, false, device,
                        pendingConsent.Token, passwordLogin: true, clientPlatform: platform) == "APPROVE";
                }
                catch (OperationCanceledException) when (!pendingConsent.Token.IsCancellationRequested)
                {
                    await feedback.Reject(AdmissionFeedback.ApprovalTimeout, pendingConsent.Token);
                    return;
                }
                if (!approved) { await feedback.Reject("denied-v2", pendingConsent.Token); return; }
            }
            finally
            {
                if (!approved) ShellBridge.Emit("session-ended", sessionId: pendingConsent.Id);
            }
        }
        stop.ThrowIfCancellationRequested();
        if (_totpPolicy.ReadPolicy() != policy || shell.IsDeviceRevoked(device))
        {
            if (pendingConsent is not null) ShellBridge.Emit("session-ended", sessionId: pendingConsent.Id);
            return;
        }
        SingleSessionAdmission.Lease? lease = _sessions.Begin(device);
        using var decision = CancellationTokenSource.CreateLinkedTokenSource(stop);
        decision.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (lease is null && hello.ReconnectOnly && knownBeforeDecision &&
                _sessions.ReadReconnectCompletion(device) is { } completion)
            {
                HostSessionLog.Write("admission_reconnect_wait state=previous-session");
                try { await completion.WaitAsync(TimeSpan.FromSeconds(5), decision.Token); }
                catch (TimeoutException)
                {
                    await feedback.Reject("admission-busy-v5", decision.Token);
                    return;
                }
                if (_totpPolicy.ReadPolicy() != policy || !await Known(device))
                {
                    await feedback.Reject("denied-v2", decision.Token);
                    return;
                }
                lease = shell.IfDeviceNotRevoked(device, () => _sessions.Begin(device));
                HostSessionLog.Write($"admission_reconnect_wait state={(lease is null ? "occupied" : "released")}");
            }

            bool replacing = lease is null;
            if (lease is null)
            {
                // A previous viewer can miss the terminal packet during a path loss.
                // Busy is retryable for cleanup, stale is terminal for an old owner.
                if (hello.ReconnectOnly && knownBeforeDecision && _sessions.IsSupersededReconnect(device))
                {
                    await feedback.Reject("admission-stale-v5", decision.Token);
                    return;
                }
                var current = _sessions.ReadReady();
                if (current is null)
                { await feedback.Reject("admission-pending-v5", decision.Token); return; }
                if (!knownBeforeDecision || !await Known(device) || hello.ReconnectOnly)
                { await feedback.Reject("admission-busy-v5", decision.Token); return; }

                var offer = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(30));
                await Wire.Write(tls, new("takeover-offer-v5", Text: offer.Value), decision.Token);
                var confirm = await Wire.Read(tls, decision.Token, 2048);
                if (confirm == new Packet("takeover-cancel-v5")) return;
                if (confirm != new Packet("takeover-confirm-v5", Text: confirm.Text) ||
                    !offer.Consume(confirm.Text, DateTimeOffset.UtcNow))
                    throw new AuthenticationException("Invalid take-over confirmation");
                if (!await Known(device))
                { await feedback.Reject("admission-busy-v5", decision.Token); return; }

                decision.Token.ThrowIfCancellationRequested();
                if (!await CheckDesktop(feedback, decision.Token)) return;
                lease = shell.IfDeviceNotRevoked(device, () => _sessions.ReserveReplacement(current, device));
                if (lease is null)
                { await feedback.Reject("admission-stale-v5", decision.Token); return; }
                // The user's decision timeout ends at confirmation. Give the
                // old session an independent, bounded cleanup interval.
                HostSessionLog.Write("session_takeover confirmed");
                decision.CancelAfter(TimeSpan.FromSeconds(12));
                await current.Completion.WaitAsync(decision.Token);
                if (Volatile.Read(ref _inputCleanupFailed) != 0)
                { await feedback.Reject(FullControlProtocol.InputUnavailable, decision.Token); return; }
                if (!await Known(device) || !_sessions.Promote(lease))
                { await feedback.Reject("admission-stale-v5", decision.Token); return; }
            }

            if (Volatile.Read(ref _inputCleanupFailed) != 0)
            { await feedback.Reject(FullControlProtocol.InputUnavailable, decision.Token); return; }
            stop.ThrowIfCancellationRequested();
            using var diagnostic = DiagnosticCorrelation.Begin();
            using var scope = pendingConsent is null ? shell.Begin() : shell.PromoteConsent(pendingConsent);
            using var policyLease = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
            using var lifetime = new HostSessionDeadline(policyLease.Token, lease.Replacement, maximumSessionDuration, idleSessionDuration);
            try
            {
                var snapshot = WindowsSessionAccess.Read();
                if (!replacing && hello.ReconnectOnly &&
                    snapshot.SessionId != snapshot.ConsoleSessionId && RecentlyYieldedToExternalRdp())
                {
                    await feedback.Reject("admission-rdp-taken-over-v1", lifetime.Token);
                    return;
                }
                (AdminInputConnection Worker, WindowsDisplaySelection Display)? locked = null;
                bool serviceInputEnabled = Environment.GetEnvironmentVariable("RELAXDESK_SERVICE_INPUT") == "1";
                if (!replacing && serviceInputEnabled && hello.RdpTakeover && !hello.ReconnectOnly &&
                    snapshot.ConnectionState == 0 && snapshot.SessionId is { } target &&
                    target != snapshot.ConsoleSessionId &&
                    WindowsSessionTable.ReadRdpPeer(target) is { } peer && !WindowsSessionTable.IsLoopbackPeer(peer) &&
                    await Known(device) && MachineAuthorizesLockedDevice(device) && scope.BindTrustedDevice(device))
                {
                    using var owner = WindowsIdentity.GetCurrent();
                    if (owner.User is { } sid && ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(sid.Value))
                    {
                        access = CurrentAccess();
                        var offer = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(28));
                        await Wire.Write(tls, new("rdp-takeover-offer-v1", Text: offer.Value), decision.Token);
                        var confirm = await Wire.Read(tls, decision.Token, 2048);
                        if (confirm == new Packet("takeover-cancel-v5")) return;
                        if (confirm != new Packet("takeover-confirm-v5", Text: confirm.Text) ||
                            !offer.Consume(confirm.Text, DateTimeOffset.UtcNow) || !await Known(device) ||
                            _totpPolicy.ReadPolicy() != policy || !MachineAuthorizesLockedDevice(device))
                            throw new AuthenticationException("Invalid RDP takeover confirmation");

                        decision.CancelAfter(TimeSpan.FromSeconds(32));
                        using var transition = CancellationTokenSource.CreateLinkedTokenSource(decision.Token, lifetime.Token);
                        bool ready = false;
                        try
                        {
                            ready = await SessionAgentClient.RequestDirectRdp(key,
                                identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256),
                                async (nonce, ct) =>
                                {
                                    await Wire.Write(tls, new(FullControlProtocol.LockedConsoleChallenge, Data: nonce), ct);
                                    var proof = await Wire.Read(tls, ct, 2048);
                                    if (proof.Data is not { Length: 64 } signature ||
                                        proof != new Packet(FullControlProtocol.LockedConsoleProof, Data: signature))
                                        throw new AuthenticationException("Invalid RDP takeover device proof");
                                    return signature;
                                }, attempt => ShellBridge.Emit("rdp-direct-request", sessionId: scope.Id, requestId: attempt),
                                policy.Revision, transition.Token);
                        }
                        catch (Exception error) when (!lifetime.Token.IsCancellationRequested &&
                            (Expected(error) || error is System.Security.SecurityException or UnauthorizedAccessException))
                        { HostSessionLog.Write($"rdp_direct_failed type={error.GetType().Name}"); }
                        snapshot = WindowsSessionAccess.Read();
                        if (!ready || snapshot.Denial is not null || snapshot.SessionId != target ||
                            WindowsSessionTable.ReadRdpPeer(target) is not { } attachedPeer || !WindowsSessionTable.IsLoopbackPeer(attachedPeer) ||
                            !await Known(device))
                        {
                            await feedback.Reject("admission-rdp-takeover-failed-v1", lifetime.Token);
                            return;
                        }
                    }
                }
                if (hello.SignInGrant is null && !replacing && serviceInputEnabled && IsMachineRecoveryCandidate(snapshot) &&
                    (totpAnswer is not null || await Known(device)) && MachineAuthorizesLockedDevice(device) &&
                    _totpPolicy.ReadPolicy() == policy && scope.BindTrustedDevice(device))
                {
                    access = CurrentAccess();
                    using var launch = CancellationTokenSource.CreateLinkedTokenSource(decision.Token, lifetime.Token);
                    try { locked = await StartLockedConsole(tls, key, policy.Revision, launch.Token); }
                    catch (HostAdmissionException error) when (error.Reason is FullControlProtocol.LockedConsoleUnsupported or FullControlProtocol.LockedConsoleOccupied)
                    {
                        ShellBridge.Emit("desktop-unavailable", desktopReason: error.Reason);
                        await feedback.Reject(error.Reason, lifetime.Token);
                        return;
                    }
                    if (locked is null)
                    {
                        ShellBridge.Emit("desktop-unavailable", desktopReason: snapshot.Denial);
                        await feedback.Reject("admission-desktop-unavailable-v5", lifetime.Token);
                        return;
                    }
                }
                await using var lockedWorker = locked?.Worker;
                using var monitor = access is null ? null : MonitorMachineAccess(access, device, policyLease);
                string? CommitAdmission()
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (_totpPolicy.ReadPolicy() != policy || shell.IsDeviceRevoked(device) ||
                        (knownBeforeDecision && !Known(device).GetAwaiter().GetResult()) ||
                        (access is not null && !MachineAccessStillValid(access, device)) ||
                        (lockedWorker is not null && !MachineAuthorizesLockedDevice(device)) ||
                        hello.SignInGrant is { } id && (!ConsoleReadyForHandoff() || !MachineAuthorizesHandoff(device, id)))
                        throw new AuthenticationException("Admission changed before session approval.");
                    bool remember = totpAnswer?.RememberDevice == true || pendingConsent?.Remember == true;
                    string? credential = null;
                    if (remember && !knownBeforeDecision)
                    {
                        credential = DeviceAdmissionCredential.Issue(identity.Certificate, device, DateTimeOffset.UtcNow);
                        if (shell.IfDeviceNotRevoked(device, () => _trust.Save(device, sourceAddress, platform).GetAwaiter().GetResult()) is null)
                            throw new AuthenticationException("Device was revoked before session approval.");
                    }
                    if (totpAnswer is not null)
                    {
                        HostSessionLog.Write($"totp_approved device={device}");
                        ShellBridge.Emit(knownBeforeDecision ? "totp-approved" : "totp-new-device",
                            sessionId: scope.Id, deviceFingerprint: device);
                    }
                    ShellBridge.Emit(lockedWorker is null ? "approved" : "locked-console-approved", sourceAddress, clientPlatform: platform,
                        sessionId: scope.Id, deviceFingerprint: device);
                    if (lockedWorker is null) scope.BindRelay(association, socket);
                    lifetime.Start();
                    return credential;
                }
                if (locked is { } authorized)
                {
                    if (_totpPolicy.ReadPolicy() != policy || shell.IsDeviceRevoked(device) ||
                        (totpAnswer is null && !await Known(device))) { await feedback.Reject("denied-v2", lifetime.Token); return; }
                    await HostConnection.RunApproved(listener, socket, tls, identity, hello, backend, null,
                        scope, lifetime.Token, null, display, _attachments, lease, _sessions, lockedWorker: authorized.Worker,
                        lockedDisplay: authorized.Display, commitAdmission: CommitAdmission, sessionDeadline: lifetime);
                    return;
                }
                if (!await CheckDesktop(feedback, decision.Token)) return;
                if (_totpPolicy.ReadPolicy() != policy || shell.IsDeviceRevoked(device) ||
                    (knownBeforeDecision && !await Known(device)) ||
                    (pendingConsent is null && !scope.BindTrustedDevice(device)))
                {
                    ShellBridge.Emit("denied", sessionId: scope.Id);
                    await feedback.Reject("denied-v2", lifetime.Token);
                    return;
                }
                var microphoneDriver = knownBeforeDecision && serviceInputEnabled && HostMicrophoneDriver.ReaderIsolationVerified
                    ? new HostMicrophoneDriver(key,
                        identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256), () => Known(device))
                    : null;
                await HostConnection.RunApproved(listener, socket, tls, identity, hello, backend, fileRoot,
                    scope, lifetime.Token, resumes, display, _attachments, lease, _sessions, commitAdmission: CommitAdmission,
                    splitStack: _splitStack, deviceFingerprint: device, microphoneDriver: microphoneDriver,
                    sessionDeadline: lifetime, chromaShortGopFixture: chromaShortGopFixture, expectedDisplayIdentity: expectedDisplayIdentity);
            }
            finally { ShellBridge.Emit("session-ended", sessionId: scope.Id); }
        }
        catch (SessionInputCleanupException)
        {
            // Fail closed: no subsequent session may inject into this desktop
            // if the previous remote input release was not confirmed.
            Volatile.Write(ref _inputCleanupFailed, 1);
            ShellBridge.Emit("admission-input-cleanup-failed");
            throw;
        }
        finally
        {
            if (lease is null && pendingConsent is not null)
                ShellBridge.Emit("session-ended", sessionId: pendingConsent.Id);
            if (lease is not null)
            {
                // No state publication from a pending contender can overwrite
                // the active Host UI. End only the lease held by this worker.
                bool clean = Volatile.Read(ref _inputCleanupFailed) == 0;
                _sessions.End(lease, clean, stop.IsCancellationRequested ? null : Listening);
            }
        }
    }

    private async Task<bool> CheckDesktop(AdmissionFeedback feedback, CancellationToken ct)
    {
        WindowsInputPrivilege.EnsureOrdinaryProcess();
        var snapshot = WindowsSessionAccess.Read();
        string? reason = snapshot.Denial;
        if (reason is null)
        {
            try { _ = WindowsDisplaySelection.ForSharing(display, out _, expectedDisplayIdentity); return true; }
            catch (Exception error) when (error is IOException or InvalidDataException or System.Runtime.InteropServices.ExternalException)
            {
                HostSessionLog.Write($"display_unavailable error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                reason = "display-unavailable";
            }
        }
        HostSessionLog.Write($"desktop_admission_blocked session={snapshot.SessionId} console_session={snapshot.ConsoleSessionId} wts_state={snapshot.ConnectionState} locked={snapshot.Locked} active_locked_console={snapshot.IsActiveLockedConsole} desktop_open_error={snapshot.InputDesktopOpenError} reason={reason}");
        ShellBridge.Emit("desktop-unavailable", desktopReason: reason);
        await feedback.Reject(reason switch
        {
            "session-locked" => AdmissionFeedback.Locked,
            "display-unavailable" => AdmissionFeedback.DisplayUnavailable,
            "session-not-active" => AdmissionFeedback.SessionInactive,
            _ => AdmissionFeedback.DesktopUnavailable
        }, ct);
        return false;
    }

    private static bool ConsoleReadyForHandoff() =>
        WindowsSessionAccess.Read() is { Denial: null, Locked: false, SessionId: > 0 } desktop &&
        desktop.SessionId == desktop.ConsoleSessionId;

    private bool MachineAccessStillValid(BootAccess access, string device) =>
        CurrentAccess() is { } live && live.Id == access.Id && live.Allows(device);

    private Timer MonitorMachineAccess(BootAccess access, string device, CancellationTokenSource lease) =>
        new(_ =>
        {
            try
            {
                if (MachineAccessStillValid(access, device)) return;
            }
            catch (Exception) { /* Lost access to the receipt invalidates the lease. */ }
            if (!lease.IsCancellationRequested && !access.Allows(device))
                ShellBridge.Emit("access-expired", deviceFingerprint: device);
            try { lease.Cancel(); } catch (ObjectDisposedException) { }
        }, null, 1000, 1000);

    internal Func<BootAccess?> CurrentAccess { get; init; } = ReadMachineAccess;

    private static BootAccess? ReadMachineAccess()
    {
        if (Environment.GetEnvironmentVariable("RELAXDESK_SERVICE_INPUT") != "1") return null;
        using var user = WindowsIdentity.GetCurrent();
        return ServiceDeploymentTrust.ReadAccess(user.User!.Value);
    }

    private bool MachineAuthorizesHandoff(string device, Guid grant)
    {
        if (Environment.GetEnvironmentVariable("RELAXDESK_SERVICE_INPUT") != "1") return false;
        using var user = WindowsIdentity.GetCurrent();
        return user.User is { } sid && ServiceDeploymentTrust.ApprovedSignInHandoff(
            sid.Value, device, identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256), grant);
    }

    private bool MachineAuthorizesLockedDevice(string device)
    {
        if (Environment.GetEnvironmentVariable("RELAXDESK_SERVICE_INPUT") != "1") return false;
        using var user = WindowsIdentity.GetCurrent();
        return user.User is { } sid && ServiceDeploymentTrust.ApprovedLockedConsoleDevice(
            sid.Value, device, identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256));
    }

    private bool CanUseMachineAuthorizedDesktop(string device)
    {
        var snapshot = WindowsSessionAccess.Read();
        return IsMachineRecoveryCandidate(snapshot) && MachineAuthorizesLockedDevice(device);
    }

    private static bool IsMachineRecoveryCandidate(WindowsSessionSnapshot snapshot) =>
        snapshot.IsActiveLockedConsole ||
        (snapshot.ConnectionState == 4 && snapshot.SessionId is > 0 and < uint.MaxValue &&
            snapshot.SessionId != snapshot.ConsoleSessionId);

    private async Task<(AdminInputConnection Worker, WindowsDisplaySelection Display)?> StartLockedConsole(
        SslStream tls, string deviceKey, Guid policyRevision, CancellationToken ct)
    {
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            if (user.User is not { } sid || !ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(sid.Value))
            {
                HostSessionLog.Write("locked_console_admission_blocked reason=machine-policy-disabled");
                return null;
            }
            if (display is not (null or "all") && _lockedDisplayIdentity is null)
            {
                HostSessionLog.Write("locked_console_display_scope_unavailable");
                return null;
            }
            string pin = identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
            WindowsDisplaySelection? selection = null;
            var worker = await AdminInputLauncher.StartLockedConsole(Guid.NewGuid(),
                async token =>
                {
                    // The broker invokes display selection only after validating
                    // the device proof and recovering the original console.
                    WindowsLockScreen.RequestSignIn(token, HostSessionLog.Write);
                    try
                    {
                        selection = await WindowsDisplaySelection.WaitForConsoleOutput(display, TimeSpan.FromSeconds(3), token, _lockedDisplayIdentity);
                        return selection.Device;
                    }
                    catch (DisplayMetadataUnavailableException) when (display is null)
                    {
                        HostSessionLog.Write("locked_console_display_fallback source=worker");
                        return ServiceDesktopProtocol.ConsolePrimary;
                    }
                }, deviceKey, pin, async (nonce, token) =>
            {
                await Wire.Write(tls, new(FullControlProtocol.LockedConsoleChallenge, Data: nonce), token);
                var proof = await Wire.Read(tls, token, 2048);
                if (proof.Data is not { Length: 64 } signature ||
                    proof != new Packet(FullControlProtocol.LockedConsoleProof, Data: signature))
                    throw new AuthenticationException("Invalid locked console proof");
                return signature;
            }, policyRevision, ct);
            try
            {
                if (selection is null && worker.Desktop?.ConsoleTopology is { } topology)
                    selection = new WindowsDisplaySelection(topology.Displays, topology.Selected);
                if (selection is null) throw new DisplayMetadataUnavailableException();
                HostSessionLog.Write("locked_console_worker_ready");
                return (worker, selection);
            }
            catch { await worker.DisposeAsync(); throw; }
        }
        catch (Exception error) when (error is not HostAdmissionException && !ct.IsCancellationRequested &&
            (Expected(error) || error is System.Security.SecurityException or UnauthorizedAccessException or System.ComponentModel.Win32Exception))
        {
            if (error is DisplayMetadataUnavailableException)
                HostSessionLog.Write("locked_console_display_unavailable");
            HostSessionLog.Write($"locked_console_device_failed type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            return null;
        }
    }

    private static bool RecentlyYieldedToExternalRdp()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RelaxDesk", "rdp-yield.json");
            if (!File.Exists(path)) return false;
            return DateTimeOffset.TryParse(File.ReadAllText(path).Trim(), out var at) &&
                DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(2);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task<bool> Known(string device)
    {
        try { return !shell.IsDeviceRevoked(device) && Array.IndexOf(await _trust.Load(), device) >= 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.Security.SecurityException)
        { return false; }
    }

    private static Task Status(SslStream stream, string value, CancellationToken ct) => Wire.Write(stream, new(value), ct);

    private static bool Expected(Exception error) => error is IOException or SocketException or AuthenticationException or
        OperationCanceledException or InvalidDataException or JsonException or CryptographicException or
        System.Runtime.InteropServices.ExternalException or System.Threading.Channels.ChannelClosedException or
        UnauthorizedAccessException or System.Security.SecurityException;
}

internal sealed class SessionInputCleanupException(Exception inner) : IOException("Could not confirm remote input release", inner);
