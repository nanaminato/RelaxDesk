using System.IO.Pipes;
using System.Security.Principal;
using System.Threading.Channels;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Session;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Session.Rdp;

namespace RelaxDesk.Session.Broker;

public sealed class SessionBrokerServer
{
    private readonly string _approvedUser,_name,_serverUser;
    private readonly SessionAgentRegistry _registry;
    private readonly SessionAgentRegistry _inputRegistry;
    private readonly SessionAgentRegistry _microphoneRegistry;
    private readonly Func<NamedPipeServerStream, string, bool>? _isTrustedMicrophoneDevice;
    private readonly Action<string> _diagnostic;

    private readonly Channel<(uint Session, uint EventType, bool Revoke)> _sessionChanges =
        Channel.CreateBounded<(uint, uint, bool)>(new BoundedChannelOptions(32){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});

    private readonly CancellationTokenSource _stop=new();
    private int _started;
    private RdpDirectAttempt? _directAttempt;

    private bool DirectTransition(uint session) => Volatile.Read(ref _directAttempt) is { Consumed: true } attempt &&
                                                   attempt.Session == session && attempt.Valid;
    public SessionBrokerServer(string approvedUser,string name=LocalAgentPipe.Name,Action<string>? diagnostic=null)
        : this(approvedUser, name, diagnostic, null) { }

    public SessionBrokerServer(string approvedUser, string name, Action<string>? diagnostic,
        Func<NamedPipeServerStream, string, bool>? isTrustedMicrophoneDevice)
    {
        this._approvedUser=LocalAgentPipe.CanonicalUser(approvedUser);LocalAgentPipe.ValidateName(name);this._name=name;
        using var own=WindowsIdentity.GetCurrent();_serverUser=own.User?.Value??throw new IOException("Broker user missing");
        _registry=new(this._approvedUser);_inputRegistry=new(this._approvedUser);this._diagnostic=diagnostic??(_=>{});
        _microphoneRegistry = new(this._approvedUser);
        this._isTrustedMicrophoneDevice = isTrustedMicrophoneDevice;
    }
    // SCM callbacks enqueue only; a full event queue ends all leases rather than dropping a security transition.
    public void InvalidateSession(uint session){if(!_sessionChanges.Writer.TryWrite((session, 0, true)))RequestStop();}
    public void OnSessionChange(uint session, uint eventType)
    {
        bool revoke = SessionAgentProtocol.WindowsSessionEventRevokesLease(eventType);
        if (!_sessionChanges.Writer.TryWrite((session, eventType, revoke)) && revoke) RequestStop();
    }
    public void RequestStop(){try{_=_stop.CancelAsync();}catch(ObjectDisposedException){}}
    public async Task Run(CancellationToken ct,Action? ready=null)
    {
        if(Interlocked.Exchange(ref _started,1)!=0)throw new InvalidOperationException("Broker is single-use");
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(_stop.Token,ct);
        using var slots=new SemaphoreSlim(7);
        var workers=new List<Task>();NamedPipeServerStream? listening=null;
        var events = Task.Run(async () =>
        {
            await foreach (var change in _sessionChanges.Reader.ReadAllAsync(lifetime.Token))
            {
                if (change.Revoke)
                {
                    bool expected = change.EventType is 4 or 7 && DirectTransition(change.Session);
                    if (!expected)
                    {
                        if (Volatile.Read(ref _directAttempt) is { } attempt && attempt.Session == change.Session)
                            attempt.Outcome.TrySetResult(false);
                        _registry.Invalidate(change.Session);
                    }
                    _inputRegistry.Invalidate(change.Session);
                    _microphoneRegistry.Invalidate(change.Session);
                }
                _diagnostic($"wts_session_change session={change.Session} event_type={change.EventType} leases_revoked={change.Revoke}");
            }
        }, lifetime.Token);
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            listening=LocalAgentPipe.CreateServer(_name,_approvedUser,_serverUser,true);ready?.Invoke();
            while(true)
            {
                try{await listening.WaitForConnectionAsync(lifetime.Token);}
                catch(IOException error)when((error.HResult&0xffff) is 109 or 232 or 233)
                {
                    // A peer may close between CreateFile and ConnectNamedPipe. Keep the name anchored while replacing it.
                    var abandoned=listening;listening=LocalAgentPipe.CreateServer(_name,_approvedUser,_serverUser,false);abandoned.Dispose();continue;
                }
                await slots.WaitAsync(lifetime.Token);
                var connected=listening;
                try{listening=LocalAgentPipe.CreateServer(_name,_approvedUser,_serverUser,false);}catch{slots.Release();throw;}
                workers.RemoveAll(task=>task.IsCompleted);
                workers.Add(Serve());
                async Task Serve(){try{await Handle(connected,lifetime.Token);}finally{connected.Dispose();slots.Release();}}
            }
        }
        catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
        finally
        {
            await lifetime.CancelAsync();_registry.Stop();_inputRegistry.Stop();_microphoneRegistry.Stop();listening?.Dispose();
            try{await events;}catch(OperationCanceledException){}
            await Task.WhenAll(workers);_stop.Dispose();
            _diagnostic("broker_stopped active_agents=0");
        }
    }
    internal static string QuoteArgument(string value)
    {
        var result = new System.Text.StringBuilder("\"");
        int slashes = 0;
        foreach (char character in value)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            result.Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private async Task Handle(NamedPipeServerStream pipe,CancellationToken ct)
    {
        SessionAgentLease? lease=null;
        System.Diagnostics.Process? inputWorker=null;
        bool inputLease=false;
        try
        {
            SessionAgentPacket registration;
            using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct))
            {deadline.CancelAfter(SessionAgentProtocol.MessageTimeout);registration=await SessionAgentProtocol.Read(pipe,deadline.Token);}
            if (registration.Kind == SessionAgentProtocol.MicrophoneGrantRequest)
            {
                await ServeMicrophoneGrant(pipe, registration, ct);
                return;
            }
            if (registration.Kind == "rdp-takeover")
            {
                // Older clients can still send this request during a rolling update.
                await Write(new("rdp-takeover-denied-v1", registration.Nonce, registration.Sequence), ct);
                return;
            }
            if (registration.Kind is SessionAgentProtocol.RdpDirectRequest or SessionAgentProtocol.RdpDirectConsume)
            {
                if (_name != LocalAgentPipe.Name || !InteractiveSessionLauncher.IsLocalSystem() ||
                    registration != new SessionAgentPacket(registration.Kind, registration.Nonce))
                    throw new System.Security.SecurityException("Direct RDP transition requires the installed LocalSystem broker");
                using var requester = LocalAgentPipe.AuthenticateClient(pipe, _approvedUser, allowDisconnected: true);
                if (registration.Kind == SessionAgentProtocol.RdpDirectRequest)
                    await RequestDirectRdp(pipe, requester, registration.Nonce, ct);
                else
                    await ConsumeDirectRdp(pipe, requester, registration.Nonce, ct);
                return;
            }
            bool lockedConsole = registration == new SessionAgentPacket("locked-console-prove", registration.Nonce);
            if (registration.Kind == "rdp-attach-authorize")
            {
                if (_name != LocalAgentPipe.Name || !InteractiveSessionLauncher.IsLocalSystem())
                    throw new System.Security.SecurityException("RDP attach authorization requires the installed LocalSystem broker");
                using var requester = LocalAgentPipe.AuthenticateClient(pipe, _approvedUser, allowDisconnected: true);
                requester.EnsureSession(allowDisconnected: true);
                bool allowed = registration.Sequence == requester.Identity.SessionId &&
                    requester.Identity.SessionId != InteractiveSessionLauncher.ReadConsoleSessionId() &&
                    ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(requester.Identity.User);
                _diagnostic($"rdp_attach_authorize session={requester.Identity.SessionId} allowed={allowed}");
                await Write(new(allowed ? "rdp-attach-authorized-v1" : "rdp-attach-denied-v1",
                    registration.Nonce, registration.Sequence), ct);
                return;
            }
            if (lockedConsole && (_name != LocalAgentPipe.Name || !InteractiveSessionLauncher.IsLocalSystem()))
                throw new System.Security.SecurityException("Locked console proof requires the installed LocalSystem broker");
            using var peer=LocalAgentPipe.AuthenticateClient(pipe,_approvedUser,allowDisconnected:lockedConsole);
            System.Action? checkLockedConsole = null;
            if (lockedConsole)
            {
                checkLockedConsole = await VerifyLockedConsoleDevice(pipe, peer, ct);
            }
            inputLease = lockedConsole || registration == new SessionAgentPacket("input-register", registration.Nonce);
            if (inputLease)
            {
                if (_name != LocalAgentPipe.Name || !InteractiveSessionLauncher.IsLocalSystem())
                    throw new System.Security.SecurityException("Service input launch requires the installed LocalSystem broker.");
                lease = _inputRegistry.Acquire(peer.Identity, new("register", registration.Nonce));
                using var launchDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                launchDeadline.CancelAfter(SessionAgentProtocol.MessageTimeout);
                var display = await Wire.Read(pipe, launchDeadline.Token, 2048);
                if (display != new Packet("service-input-display-v1", Text: display.Text) || !AdminInputChannel.ValidDisplay(display.Text) ||
                    !lockedConsole && display.Text == ServiceDesktopProtocol.ConsolePrimary)
                    throw new InvalidDataException("Invalid service input display request");
                // All executable paths, SID, PID and target session are derived by the broker.
                // A client can supply only an opaque grant and a bounded display identity.
                string executable = ServiceDeploymentTrust.ResolveElevatedInput(_approvedUser);
                var request = new AdminInputLaunchRequest(Guid.ParseExact(registration.Nonce, "N"), peer.Identity.ProcessId, _approvedUser, display.Text!);
                peer.EnsureActive();
                checkLockedConsole?.Invoke();
                uint pid = InteractiveSessionLauncher.LaunchInConsoleSession(executable,
                    (lockedConsole ? "--locked-console-input " : "--service-input ") +
                    string.Join(" ", request.Arguments().Select(QuoteArgument)), peer.Identity.SessionId);
                inputWorker = System.Diagnostics.Process.GetProcessById(checked((int)pid));
                await Write(new("input-started", lease.Nonce, pid, lease.Id), ct);
                _diagnostic($"service_input_started session={peer.Identity.SessionId} coordinator_pid={peer.Identity.ProcessId} worker_pid={pid}");
            }
            else
            {
                lease=_registry.Acquire(peer.Identity,registration);
                await Write(lease.Approval,ct);
            }_diagnostic($"agent_registered session={peer.Identity.SessionId} pid={peer.Identity.ProcessId}");
            long lastSecureAttention = 0;
            void SecureAttention()
            {
                long now = Environment.TickCount64;
                if (lastSecureAttention != 0 && now - lastSecureAttention < 2000) return;
                lastSecureAttention = now;
                try
                {
                    bool submitted = LockedConsoleRecovery.TrySendSecureAttention(pipe, peer);
                    _diagnostic($"locked_console_sas session={peer.Identity.SessionId} submitted={submitted}");
                }
                catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or System.ComponentModel.Win32Exception)
                {
                    _diagnostic($"locked_console_sas_unavailable session={peer.Identity.SessionId} hresult=0x{error.HResult:X8}");
                }
            }
            while(true)
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(SessionAgentProtocol.MessageTimeout);
                var reading=SessionAgentProtocol.Read(pipe,deadline.Token);
                if(await Task.WhenAny(reading,lease.Revoked)==lease.Revoked)
                {await deadline.CancelAsync();try{await reading;}catch(OperationCanceledException){}break;}
                var packet=await reading;
                peer.EnsureSession(allowDisconnected: !inputLease && DirectTransition(peer.Identity.SessionId));
                checkLockedConsole?.Invoke();
                await Write(lease.Accept(packet, lockedConsole ? SecureAttention : null),ct);
            }
        }
        catch(Exception error){_diagnostic($"agent_ended session={lease?.Identity.SessionId} input_lease={inputLease} error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");}
        finally
        {
            bool workerExited = inputWorker is null;
            if(lease is not null)
            {
                using var terminal=new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try{await Write(new("stopped",lease.Nonce,Lease:lease.Id),terminal.Token);}catch(Exception){}
            }
            if (inputWorker is not null)
            {
                try
                {
                    // The coordinator normally sends End and receives the release acknowledgement first.
                    // A dead/revoked coordinator must not leave an input worker behind.
                    bool forced = !inputWorker.HasExited && !inputWorker.WaitForExit(1500);
                    if (forced) inputWorker.Kill();
                    workerExited = inputWorker.HasExited || inputWorker.WaitForExit(1500);
                    int? exit = workerExited ? inputWorker.ExitCode : null;
                    _diagnostic($"input_worker_released worker_pid={inputWorker.Id} exit_code={exit} forced={forced}");
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception error) { _diagnostic($"input_worker_cleanup_failed error={error.NativeErrorCode}"); }
                finally { inputWorker.Dispose(); }
            }
            if (lease is not null)
            {
                if (workerExited)
                {
                    (inputLease ? _inputRegistry : _registry).Release(lease);
                    _diagnostic($"agent_released session={lease.Identity.SessionId}");
                }
                else
                {
                    _inputRegistry.Invalidate(lease.Identity.SessionId);
                    _diagnostic($"input_worker_release_unconfirmed session={lease.Identity.SessionId} slot_retained=true");
                }
            }
        }
        async Task Write(SessionAgentPacket packet,CancellationToken token)
        {using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(TimeSpan.FromSeconds(2));await SessionAgentProtocol.Write(pipe,packet,deadline.Token);}
    }

    private async Task RequestDirectRdp(NamedPipeServerStream pipe, AuthenticatedAgent requester, string id, CancellationToken ct)
    {
        var check = await VerifyLockedConsoleDevice(pipe, requester, ct, direct: true);
        var inventory = WindowsSessionTable.ReadSnapshot();
        var session = requester.Identity.SessionId;
        var target = inventory.Find(session);
        if (session == inventory.ConsoleSessionId || target is not { State: WtsConnectState.Active, UserSid: { } sid } ||
            sid != requester.Identity.User || inventory.OwnedBy(sid).Count() != 1 ||
            WindowsSessionTable.ReadRdpPeer(session, inventory.RdpListenerPort) is not { } peer ||
            WindowsSessionTable.IsLoopbackPeer(peer))
            throw new System.Security.SecurityException("Direct RDP target no longer eligible");
        var attempt = new RdpDirectAttempt(id, requester, inventory.ConsoleSessionId, peer, check);
        if (Interlocked.CompareExchange(ref _directAttempt, attempt, null) is not null)
            throw new IOException("An RDP transition is already pending");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RdpDirectAttempt.WindowMilliseconds);
        try
        {
            await SessionAgentProtocol.Write(pipe, new(SessionAgentProtocol.RdpDirectGrant, id, attempt.ExpiresAt), ct);
            _diagnostic($"rdp_direct_granted attempt={id} session={session}");
            var closed = pipe.ReadAsync(new byte[1], deadline.Token).AsTask();
            if (await Task.WhenAny(closed, attempt.Outcome.Task) == closed) return;
            bool success = await attempt.Outcome.Task;
            await SessionAgentProtocol.Write(pipe, new(success ? SessionAgentProtocol.RdpDirectReady : SessionAgentProtocol.RdpDirectFailed, id), ct);
        }
        finally
        {
            await deadline.CancelAsync();
            attempt.Outcome.TrySetResult(false);
            Interlocked.CompareExchange(ref _directAttempt, null, attempt);
        }
    }

    private async Task ConsumeDirectRdp(NamedPipeServerStream pipe, AuthenticatedAgent shell, string id, CancellationToken ct)
    {
        if (!_registry.IsCurrentAgent(shell.Identity) || Volatile.Read(ref _directAttempt) is not { } attempt ||
            attempt.Id != id || !attempt.Consume(shell))
        {
            await SessionAgentProtocol.Write(pipe, new(SessionAgentProtocol.RdpDirectFailed, id), ct);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, attempt.ExpiresAt - Environment.TickCount64)));
        bool success = false;
        try
        {
            await SessionAgentProtocol.Write(pipe, new(SessionAgentProtocol.RdpDirectGrant, id, attempt.ExpiresAt), deadline.Token);
            _diagnostic($"rdp_direct_consumed attempt={id} session={attempt.Session}");
            var result = SessionAgentProtocol.Read(pipe, deadline.Token);
            if (await Task.WhenAny(result, attempt.Outcome.Task) == result)
                success = await result == new SessionAgentPacket(SessionAgentProtocol.RdpDirectReady, id) &&
                    attempt.Valid && LocalAgentPipe.SessionActive(attempt.Session);
        }
        finally
        {
            attempt.Outcome.TrySetResult(success);
            _diagnostic($"rdp_direct_finished attempt={id} session={attempt.Session} ready={success}");
        }
        await SessionAgentProtocol.Write(pipe, new(success ? SessionAgentProtocol.RdpDirectReady : SessionAgentProtocol.RdpDirectFailed, id), ct);
    }

    private async Task ServeMicrophoneGrant(NamedPipeServerStream pipe, SessionAgentPacket request, CancellationToken cancellation)
    {
        if (!BrokerMicrophoneGrant.ReaderIsolationVerified || _isTrustedMicrophoneDevice is null ||
            _name != LocalAgentPipe.Name || !InteractiveSessionLauncher.IsLocalSystem() ||
            request != new SessionAgentPacket(SessionAgentProtocol.MicrophoneGrantRequest, request.Nonce) ||
            !Guid.TryParseExact(request.Nonce, "N", out var epoch) || epoch == Guid.Empty)
            throw new UnauthorizedAccessException("Microphone driver grants are unavailable");

        using var peer = LocalAgentPipe.AuthenticateClient(pipe, _approvedUser, allowDisconnected: false, requireLogon: true);
        var lease = _microphoneRegistry.Acquire(peer.Identity, new("register", request.Nonce));
        try
        {
            using var authorization = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            authorization.CancelAfter(SessionAgentProtocol.MessageTimeout);
            await BrokerMicrophoneAuthorization.Verify(pipe, fingerprint => _isTrustedMicrophoneDevice(pipe, fingerprint),
                authorization.Token);
            peer.EnsureActive();
            if (lease.Revoked.IsCompleted)
                throw new UnauthorizedAccessException("Microphone grant was not approved for this logon");
            cancellation.ThrowIfCancellationRequested();
            using var grant = BrokerMicrophoneGrant.Issue(peer);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            lifetime.CancelAfter(SessionAgentProtocol.MessageTimeout);
            if (lease.Revoked.IsCompleted) return;
            await SessionAgentProtocol.Write(pipe, new(SessionAgentProtocol.MicrophoneGrantIssued, request.Nonce,
                grant.RemoteHandle, grant.Generation.ToString("x32")), lifetime.Token);
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            var closed = pipe.ReadAsync(new byte[1], lifetime.Token).AsTask();
            await Task.WhenAny(closed, lease.Revoked);
            await lifetime.CancelAsync();
            try { await closed; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
        finally { _microphoneRegistry.Release(lease); }
    }

    private async Task<System.Action> VerifyLockedConsoleDevice(NamedPipeServerStream pipe, AuthenticatedAgent requester, CancellationToken ct, bool direct = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var profile = await Wire.Read(pipe, token, 2048);
        string pin = profile.Text!;
        var files = new ServiceFilePolicy(ServiceFilePolicy.MachineRoot);
        if (profile.Data is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(profile.Data);
        if (!LockedConsoleAuthorization.IsValid(profile, Environment.TickCount64))
            throw new InvalidDataException("Invalid locked console device profile");
        string key = profile.DeviceKey!;
        using var publicKey = DeviceIdentity.Import(key);
        bool Trusted(string fingerprint) =>
            ServiceDeploymentTrust.ApprovedLockedConsoleDevice(files, _approvedUser, fingerprint, pin);
        if (!Trusted(DeviceIdentity.Fingerprint(publicKey)))
            throw new System.Security.SecurityException("Locked console device is not machine-authorized");
        var challenge = new LockedConsoleChallenge(requester.Identity, key, pin, TimeProvider.System);
        await Wire.Write(pipe, new(FullControlProtocol.LockedConsoleChallenge, Data: challenge.Nonce), token);
        var proof = await Wire.Read(pipe, token, 2048);
        requester.EnsureSession(allowDisconnected: true);
        if (!LockedConsoleAuthorization.IsValid(profile, Environment.TickCount64) ||
            proof.Data is not { Length: 64 } signature ||
            proof != new Packet(FullControlProtocol.LockedConsoleProof, Data: signature) ||
            !challenge.TryVerify(requester.Identity, signature, Trusted))
            throw new System.Security.SecurityException("Locked console device proof rejected");
        _diagnostic($"locked_console_device_verified session={requester.Identity.SessionId} pid={requester.Identity.ProcessId}");
        string fingerprint = DeviceIdentity.Fingerprint(publicKey);
        if (direct)
            return () =>
            {
                if (!Trusted(fingerprint)) throw new System.Security.SecurityException("Direct RDP policy was revoked");
            };
        using (var recovery = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            recovery.CancelAfter(TimeSpan.FromSeconds(6));
            try { await LockedConsoleRecovery.Recover(pipe, requester, () => Trusted(fingerprint), recovery.Token); }
            catch (Exception error)
            {
                int? win32 = (error as System.ComponentModel.Win32Exception)?.NativeErrorCode;
                _diagnostic($"locked_console_recovery_failed session={requester.Identity.SessionId} type={error.GetType().Name} hresult=0x{error.HResult:X8} win32={win32}");
                if (win32 == LockedConsoleRecovery.ConsoleReconnectUnsupported)
                    await Wire.Write(pipe, new(FullControlProtocol.LockedConsoleUnsupported), token);
                else if (error is LockedConsoleOccupiedException)
                    await Wire.Write(pipe, new(FullControlProtocol.LockedConsoleOccupied), token);
                throw;
            }
        }
        _diagnostic($"locked_console_session_recovered session={requester.Identity.SessionId}");
        void CheckLease()
        {
            if (!Trusted(fingerprint) || !LockedConsoleRecovery.IsOriginalConsole(requester))
                throw new System.Security.SecurityException("Locked console lease was revoked or lost its console");
        }
        CheckLease();
        await Wire.Write(pipe, new("locked-console-device-verified-v1"), token);
        return CheckLease;
    }
}
