using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Broker;
using RelaxDesk.Smoke.Support;

namespace RelaxDesk.Smoke.Session;

internal static class SessionBrokerSmoke
{
    private sealed class ProofClock : TimeProvider
    {
        internal long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
    public static async Task Run(string application)
    {
        int count=0;void Check(bool condition){if(!condition)throw new IOException($"Broker IPC check {count+1} failed");count++;}
        await VerifyLockScreenHandoff(Check);
        var requester = new SessionAgentIdentity("S-1-5-21-1-2-3-1001", 2, 10);
        await VerifyConsoleRecovery(requester, Check);
        Check(LockedConsoleRecovery.Decide(requester, requester.User, 2, 0, null, null) ==
              LockedConsoleRecovery.Action.AlreadyAttached);
        Check(LockedConsoleRecovery.Decide(requester, requester.User, 1, 4, 1, false) ==
              LockedConsoleRecovery.Action.Attach);
        Check(LockedConsoleRecovery.Decide(requester, requester.User, 1, 4, 0, false) ==
              LockedConsoleRecovery.Action.Attach);
        foreach (var (owner, console, sourceState, targetState, occupied) in
                 new (string?, uint, int?, int?, bool?)[]
                 {
                     (null, 1, 4, 1, false), ("other", 1, 4, 1, false),
                     (requester.User, 0, 4, 1, false), (requester.User, uint.MaxValue, 4, 1, false),
                     (requester.User, 1, 4, 1, true), (requester.User, 1, 4, 1, null),
                     (requester.User, 1, 4, 4, false), (requester.User, 1, 0, 1, false),
                     (requester.User, 2, 4, null, null)
                 })
        {
            try
            {
                _ = LockedConsoleRecovery.Decide(requester, owner, console, sourceState, targetState, occupied);
                throw new IOException("Unsafe console recovery route was accepted");
            }
            catch (SecurityException) { Check(true); }
        }
        using (var device = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var clock = new ProofClock();
            string pin = new('A', 64);
            string publicKey = DeviceIdentity.Export(device);
            string fingerprint = DeviceIdentity.Fingerprint(device);
            var grantProfile = LockedConsoleAuthorization.Create(publicKey, pin, Guid.NewGuid(), 1000);
            Check(LockedConsoleAuthorization.IsValid(grantProfile, 1000));
            Check(!LockedConsoleAuthorization.IsValid(grantProfile, grantProfile.Sequence));
            Check(!LockedConsoleAuthorization.IsValid(grantProfile with { Origin = "invalid" }, 1000));
            Check(!LockedConsoleAuthorization.IsValid(grantProfile with { Data = new byte[16] }, 1000));
            Check(!LockedConsoleAuthorization.IsValid(grantProfile with { Kind = "locked-console-profile-v1" }, 1000));
            bool Trusted(string value) => value == fingerprint;
            LockedConsoleChallenge Issue() => new(requester, publicKey, pin, clock);
            var proof = Issue();
            byte[] signature = DeviceIdentity.SignLockedConsole(device, proof.Nonce, pin);
            Check(proof.TryVerify(requester, signature, Trusted));
            Check(!proof.TryVerify(requester, signature, Trusted));
            proof = Issue();
            Check(!proof.TryVerify(requester with { SessionId = 3 },
                DeviceIdentity.SignLockedConsole(device, proof.Nonce, pin), Trusted));
            proof = Issue();
            Check(!proof.TryVerify(requester with { ProcessId = 11 },
                DeviceIdentity.SignLockedConsole(device, proof.Nonce, pin), Trusted));
            proof = Issue();
            Check(!proof.TryVerify(requester, DeviceIdentity.Sign(device, proof.Nonce, pin), Trusted));
            proof = Issue();
            Check(!proof.TryVerify(requester, DeviceIdentity.SignLockedConsole(device, proof.Nonce, new string('B', 64)), Trusted));
            proof = Issue();
            Check(!proof.TryVerify(requester, DeviceIdentity.SignLockedConsole(device, proof.Nonce, pin), _ => false));
            proof = Issue();
            clock.Ticks = TimeSpan.FromSeconds(10).Ticks;
            Check(!proof.TryVerify(requester, DeviceIdentity.SignLockedConsole(device, proof.Nonce, pin), Trusted));
        }
        foreach (string argument in new[] { @"\\.\DISPLAY1", "all", "space name", "quote\" --inject", @"ends-with\", "" })
        {
            nint parsed = CommandLineToArgvW("test.exe " + SessionBrokerServer.QuoteArgument(argument), out int argc);
            try { Check(parsed != 0 && argc == 2 && Marshal.PtrToStringUni(Marshal.ReadIntPtr(parsed, IntPtr.Size)) == argument); }
            finally { if (parsed != 0) LocalFree(parsed); }
        }
        using var identity=WindowsIdentity.GetCurrent();string own=identity.User!.Value;
        long currentLogon = LocalAgentPipe.ReadAuthenticationId(identity.AccessToken);
        Check(currentLogon != 0 && LocalAgentPipe.MatchesInteractiveLogon(identity.AccessToken, currentLogon));
        Check(!LocalAgentPipe.MatchesInteractiveLogon(identity.AccessToken, 0));
        var descriptor=new RawSecurityDescriptor(LocalAgentPipe.SecurityDescriptor(own,"S-1-5-19"));
        var ownerAce=descriptor.DiscretionaryAcl!.Cast<CommonAce>().Single(ace=>ace.SecurityIdentifier.Value==own);
        Check((ownerAce.AccessMask&4)==0&&(ownerAce.AccessMask&3)==3);
        Check((descriptor.ControlFlags&ControlFlags.DiscretionaryAclProtected)!=0);
        Check(typeof(SessionAgentClient).Assembly.GetReferencedAssemblies().All(reference=>reference.Name is not ("RelaxDesk.Windows" or "PresentationFramework" or "PresentationCore")));
        string serviceFolder=Path.GetDirectoryName(Path.GetFullPath(application))!;
        Check(!File.Exists(Path.Combine(serviceFolder,"RelaxDesk.Native.dll"))&&!File.Exists(Path.Combine(serviceFolder,"RelaxDesk.Windows.dll")));
        Guid grant = Guid.NewGuid();
        using (var adminServer = LocalAgentPipe.CreateAdminServer(grant, own))
        using (var adminDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            bool duplicateDenied = false;
            try { using var duplicate = LocalAgentPipe.CreateAdminServer(grant, own); }
            catch (Win32Exception error) when (error.NativeErrorCode == 5) { duplicateDenied = true; }
            Check(duplicateDenied);
            var accepting = adminServer.WaitForConnectionAsync(adminDeadline.Token);
            using var adminClient = await LocalAgentPipe.ConnectAdmin(grant, adminDeadline.Token);
            await accepting;
            int pid = Environment.ProcessId;
            LocalAgentPipe.AuthenticateAdminCoordinator(adminClient, pid, own);
            LocalAgentPipe.AuthenticateAdminWorker(adminServer, pid, Environment.ProcessPath!);
            try
            {
                LocalAgentPipe.AuthenticateAdminWorker(adminServer, pid, Environment.ProcessPath! + ".wrong");
                throw new IOException("Wrong administrator worker image was accepted");
            }
            catch (SecurityException) { Check(true); }
            Check(adminServer.IsConnected);
            bool rejected = false;
            try { LocalAgentPipe.AuthenticateAdminWorker(adminServer, pid + 1); }
            catch (SecurityException) { rejected = true; }
            Check(rejected);
            rejected = false;
            try { LocalAgentPipe.AuthenticateAdminCoordinator(adminClient, pid, "S-1-5-21-1-2-3-1001"); }
            catch (SecurityException) { rejected = true; }
            Check(rejected);
        }
        Guid desktopGrant = Guid.NewGuid();
        using (var desktopServer=LocalAgentPipe.CreateDesktopServer(desktopGrant,own))
        using (var inputServer=LocalAgentPipe.CreateAdminServer(desktopGrant,own))
        using (var desktopDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            bool duplicateDenied=false;
            try { using var duplicate=LocalAgentPipe.CreateDesktopServer(desktopGrant,own); }
            catch(Win32Exception error)when(error.NativeErrorCode==5){duplicateDenied=true;}
            Check(duplicateDenied);
            var accepting=desktopServer.WaitForConnectionAsync(desktopDeadline.Token);
            using var desktopPeer=await LocalAgentPipe.ConnectDesktop(desktopGrant,desktopDeadline.Token);
            await accepting;
            LocalAgentPipe.AuthenticateAdminCoordinator(desktopPeer,Environment.ProcessId,own);
            await Wire.Write(desktopPeer,new(ServiceDesktopProtocol.Ready,Origin:desktopGrant.ToString("N")),desktopDeadline.Token);
            _=await Wire.Read(desktopServer,desktopDeadline.Token);
            try {LocalAgentPipe.AuthenticateAdminWorker(desktopServer,Environment.ProcessId,Environment.ProcessPath!,systemWorker:true);throw new IOException("Ordinary capture peer impersonated SYSTEM");}
            catch(SecurityException){Check(true);}
            Check(inputServer.IsConnected==false&&desktopServer.IsConnected);
        }
        Guid systemGrant = Guid.NewGuid();
        using (var systemServer = LocalAgentPipe.CreateAdminServer(systemGrant, own))
        using (var systemDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var accepting = systemServer.WaitForConnectionAsync(systemDeadline.Token);
            using var ordinaryPeer = await LocalAgentPipe.ConnectAdmin(systemGrant, systemDeadline.Token);
            await accepting;
            await Wire.Write(ordinaryPeer, new(AdminInputChannel.Ready, Origin: systemGrant.ToString("N")), systemDeadline.Token);
            _ = await Wire.Read(systemServer, systemDeadline.Token);
            try
            {
                LocalAgentPipe.AuthenticateAdminWorker(systemServer, Environment.ProcessId, Environment.ProcessPath!, systemWorker: true);
                throw new IOException("Ordinary peer impersonated a SYSTEM input worker");
            }
            catch (SecurityException) { Check(true); }
        }
        Guid mismatchedGrant = Guid.NewGuid();
        using (var wrongServer = LocalAgentPipe.CreateAdminServer(mismatchedGrant, own))
        using (var wrongDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var serverHandle = wrongServer.SafePipeHandle;
            var accepting = AdminInputConnection.Accept(wrongServer, mismatchedGrant, Environment.ProcessId, wrongDeadline.Token);
            using var peer = await LocalAgentPipe.ConnectAdmin(mismatchedGrant, wrongDeadline.Token);
            await Wire.Write(peer, new(AdminInputChannel.Ready, Origin: grant.ToString("N")), wrongDeadline.Token);
            bool rejected = false;
            try { await using var unexpected = await accepting; }
            catch (SecurityException) { rejected = true; }
            Check(rejected && serverHandle.IsClosed);
            Check(await peer.ReadAsync(new byte[1], wrongDeadline.Token) == 0);
        }
        Guid liveGrant = Guid.NewGuid();
        using (var adminServer = LocalAgentPipe.CreateAdminServer(liveGrant, own))
        using (var adminTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var accepting = AdminInputConnection.Accept(adminServer, liveGrant, Environment.ProcessId, adminTimeout.Token);
            using var peer = await LocalAgentPipe.ConnectAdmin(liveGrant, adminTimeout.Token);
            await Wire.Write(peer, new(AdminInputChannel.Ready, Origin: liveGrant.ToString("N")), adminTimeout.Token);
            await using var connection = await accepting;
            await connection.Release(adminTimeout.Token);
            var access = new AccessGate();
            access.Approve(inputVersion: InputProtocol.Version);
            access.RevokeInput();
            Check(!await connection.Send(new("move"), adminTimeout.Token, display: "all", stillAuthorized: () => access.InputAuthorized));
            access.Approve(inputVersion: InputProtocol.Version);
            var forwarding = connection.Send(new("move"), adminTimeout.Token, display: "all", stillAuthorized: () => access.InputAuthorized);
            var releaseAfterInput = connection.Release(adminTimeout.Token);
            Check(await forwarding);
            await releaseAfterInput;
            Check(await Wire.Read(peer, adminTimeout.Token) == new Packet("admin-input-release", 1, Origin: liveGrant.ToString("N")));
            Check(await Wire.Read(peer, adminTimeout.Token) == new Packet("admin-input-display", 2, Text: "all", Origin: liveGrant.ToString("N")));
            var command = await Wire.Read(peer, adminTimeout.Token);
            Check(command == new Packet("admin-input", 3, Origin: liveGrant.ToString("N"), Input: new("move")));
            Check(await Wire.Read(peer, adminTimeout.Token) == new Packet("admin-input-release", 4, Origin: liveGrant.ToString("N")));
            Check(await Wire.Read(peer, adminTimeout.Token) == new Packet("admin-input-heartbeat", 5, Origin: liveGrant.ToString("N")));
            string binding = liveGrant.ToString("N");
            var text = new RemoteInput("text", Text: new string('中', InputProtocol.MaximumTextUnits));
            Task<bool>? inFlight = null, queued = null;
            Func<bool> stillAuthorized = () => access.InputAuthorized;
            Check(access.TryExecuteInput(InputProtocol.Encode(text, 1), () =>
                inFlight = connection.Send(text, adminTimeout.Token, stillAuthorized: stillAuthorized)));
            Check(inFlight is { IsCompleted: false });
            Check(access.TryExecuteInput(InputProtocol.Encode(new("move"), 2), () =>
                queued = connection.Send(new("move"), adminTimeout.Token, stillAuthorized: stillAuthorized)));
            access.RevokeInput();
            Check(queued is { IsCompleted: false });
            var finalRelease = connection.Release(adminTimeout.Token);
            Check(await Wire.Read(peer, adminTimeout.Token) == new Packet("admin-input", 6, Origin: binding, Input: text));
            Check(await inFlight! && !await queued!);
            await finalRelease;
            Check(await Wire.Read(peer, adminTimeout.Token) == new Packet("admin-input-release", 7, Origin: binding));
            var closing = connection.End(adminTimeout.Token);
            var endRequest = await Wire.Read(peer, adminTimeout.Token);
            Check(endRequest == new Packet("admin-input-end", endRequest.Sequence, Origin: binding) && endRequest.Sequence >= 8);
            Check(!closing.IsCompleted);
            bool lateInputRejected = false;
            try { await connection.Send(new("move"), adminTimeout.Token); }
            catch (OperationCanceledException) when (!adminTimeout.IsCancellationRequested) { lateInputRejected = true; }
            Check(lateInputRejected && !closing.IsCompleted);
            await Wire.Write(peer, new("admin-input-ended", endRequest.Sequence, Origin: binding), adminTimeout.Token);
            await closing;
            byte[] end = new byte[1];
            Check(await peer.ReadAsync(end, adminTimeout.Token) == 0);
        }
        Guid launchGrant = Guid.NewGuid();
        var launchRequest = new AdminInputLaunchRequest(launchGrant, Environment.ProcessId, own, "all");
        Check(AdminInputLaunchRequest.Parse(launchRequest.Arguments()) == launchRequest);
        var arguments = launchRequest.Arguments();
        Check(AdminInputLaunchRequest.Parse([arguments[0], "+" + arguments[1], own, "all"]) is null);
        Check(AdminInputLaunchRequest.Parse([arguments[0], arguments[1], "S-1-5-18", "all"]) is null);
        Check(AdminInputLaunchRequest.Parse([arguments[0], arguments[1], own, "all\n"]) is null);
        Check(AdminInputLaunchRequest.Parse([..arguments, "extra"]) is null);
        Guid silentGrant = Guid.NewGuid();
        using (var silentServer = LocalAgentPipe.CreateAdminServer(silentGrant, own))
        using (var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            var accepting = AdminInputConnection.Accept(silentServer, silentGrant, Environment.ProcessId, testDeadline.Token);
            using var peer = await LocalAgentPipe.ConnectAdmin(silentGrant, testDeadline.Token);
            string binding = silentGrant.ToString("N");
            await Wire.Write(peer, new(AdminInputChannel.Ready, Origin: binding), testDeadline.Token);
            await using var connection = await accepting;
            var revoking = connection.End(testDeadline.Token);
            Check(await Wire.Read(peer, testDeadline.Token) == new Packet("admin-input-end", 1, Origin: binding));
            bool timedOut = false;
            try { await revoking; }
            catch (IOException error) when (error.InnerException is OperationCanceledException && !testDeadline.IsCancellationRequested)
            { timedOut = true; }
            Check(timedOut && await peer.ReadAsync(new byte[1], testDeadline.Token) == 0);
        }
        using (var replacement = LocalAgentPipe.CreateAdminServer(silentGrant, own))
            Check(!replacement.IsConnected);
        Guid badReleaseGrant = Guid.NewGuid();
        using (var server = LocalAgentPipe.CreateAdminServer(badReleaseGrant, own))
        using (var releaseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            string binding = badReleaseGrant.ToString("N");
            var accepting = AdminInputConnection.Accept(server, badReleaseGrant, Environment.ProcessId, releaseDeadline.Token);
            using var peer = await LocalAgentPipe.ConnectAdmin(badReleaseGrant, releaseDeadline.Token);
            await Wire.Write(peer, new(AdminInputChannel.Ready, Origin: binding), releaseDeadline.Token);
            await using var connection = await accepting;
            var revoking = connection.End(releaseDeadline.Token);
            var end = await Wire.Read(peer, releaseDeadline.Token);
            Check(end == new Packet("admin-input-end", 1, Origin: binding));
            await Wire.Write(peer, new("admin-input-ended", end.Sequence + 1, Origin: binding), releaseDeadline.Token);
            bool rejected = false;
            try { await revoking; }
            catch (IOException error) when (error.InnerException is null) { rejected = true; }
            Check(rejected && await peer.ReadAsync(new byte[1], releaseDeadline.Token) == 0);
        }
        Guid lostWorkerGrant = Guid.NewGuid();
        using (var lostServer = LocalAgentPipe.CreateAdminServer(lostWorkerGrant, own))
        using (var lostDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var accepting = AdminInputConnection.Accept(lostServer, lostWorkerGrant, Environment.ProcessId, lostDeadline.Token);
            using (var peer = await LocalAgentPipe.ConnectAdmin(lostWorkerGrant, lostDeadline.Token))
            {
                await Wire.Write(peer, new(AdminInputChannel.Ready, Origin: lostWorkerGrant.ToString("N")), lostDeadline.Token);
                await using var connected = await accepting;
                peer.Dispose();
                bool disconnected = false;
                try { await connected.Completion.WaitAsync(lostDeadline.Token); }
                catch (IOException) { disconnected = true; }
                Check(disconnected && !lostDeadline.IsCancellationRequested);
            }
        }
        using (var replacement = LocalAgentPipe.CreateAdminServer(lostWorkerGrant, own))
            Check(!replacement.IsConnected);
        string fixtureExecutable = Path.GetFullPath(application);
        foreach (Exception failure in new Exception[]
                 {
                     new SecurityException("Missing protected deployment"),
                     new UnauthorizedAccessException("Protected deployment is unreadable")
                 })
        {
            var deniedGrant = Guid.NewGuid();
            try
            {
                _ = await AdminInputLauncher.Start(deniedGrant, "all", own,
                    _ => throw failure,
                    _ => throw new InvalidOperationException("Unavailable deployment reached a process launch"), CancellationToken.None);
                throw new IOException("Unavailable administrator deployment was accepted");
            }
            catch (AdminInputDeploymentException error) { Check(ReferenceEquals(error.InnerException, failure)); }
            using var deniedPipe = LocalAgentPipe.CreateAdminServer(deniedGrant, own);
            Check(!deniedPipe.IsConnected);
        }
        Guid revokedDuringInspection = Guid.NewGuid();
        using (var existing = LocalAgentPipe.CreateAdminServer(revokedDuringInspection, own))
        using (var revoked = new CancellationTokenSource())
        {
            try
            {
                _ = await AdminInputLauncher.Start(revokedDuringInspection, "all", own, _ =>
                {
                    revoked.Cancel();
                    return fixtureExecutable;
                }, _ => throw new IOException("Revoked grant reached process launch"), revoked.Token);
                throw new IOException("Revoked administrator inspection continued");
            }
            catch (OperationCanceledException error) { Check(error.CancellationToken == revoked.Token && !existing.IsConnected); }
        }
        bool intercepted = false;
        try
        {
            _ = await AdminInputLauncher.Start(launchGrant, "all", own,
                sid => sid == own ? fixtureExecutable : throw new IOException("Incorrect launch owner"),
                info =>
                {
                    intercepted = true;
                    Check(info.FileName == fixtureExecutable && info.UseShellExecute && info.Verb == "runas");
                    Check(info.WorkingDirectory == Path.GetDirectoryName(fixtureExecutable));
                    Check(info.ArgumentList.SequenceEqual([launchGrant.ToString("N"), Environment.ProcessId.ToString(), own, "all"]));
                    throw new Win32Exception(1223);
                }, CancellationToken.None);
            throw new IOException("Expected local elevation cancellation");
        }
        catch (OperationCanceledException) { Check(intercepted); }
        using (var afterCancel = LocalAgentPipe.CreateAdminServer(launchGrant, own))
            Check(!afterCancel.IsConnected);
        Guid abandonedGrant = Guid.NewGuid();
        using (var launchCancellation = new CancellationTokenSource())
        using (var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dismissPrompt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var abandoned = AdminInputLauncher.Start(abandonedGrant, "all", own, _ => fixtureExecutable, _ =>
            {
                launchEntered.SetResult();
                dismissPrompt.Task.GetAwaiter().GetResult();
                throw new Win32Exception(1223);
            }, launchCancellation.Token);
            try
            {
                await launchEntered.Task.WaitAsync(testDeadline.Token);
                launchCancellation.Cancel();
                try
                {
                    await abandoned.WaitAsync(testDeadline.Token);
                    throw new IOException("Expected abandoned launch to cancel");
                }
                catch (OperationCanceledException error) when (error.CancellationToken == launchCancellation.Token) { }
                using var nextServer = LocalAgentPipe.CreateAdminServer(abandonedGrant, own);
                Check(!nextServer.IsConnected && !dismissPrompt.Task.IsCompleted);
            }
            finally { dismissPrompt.TrySetResult(); }
        }
        string name="RelaxDesk.Test."+Guid.NewGuid().ToString("N");
        using var child=Process.Start(ChildProcess.Create(application,"--pipe-contract-server",name,"--owner-sid",own))??throw new IOException("Broker child launch failed");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(35));Task<string>? logs=null;SessionAgentClient? active=null;bool passed=false;
        async Task Deny(Func<Task> work){bool rejected=false;try{await work();}catch(Exception error)when(error is IOException or SecurityException or InvalidDataException or Win32Exception){rejected=true;}Check(rejected);}
        try
        {
            Check(await child.StandardOutput.ReadLineAsync(deadline.Token)=="BROKER_READY");logs=child.StandardOutput.ReadToEndAsync(deadline.Token);
            await Deny(async()=>{using var pipe=await LocalAgentPipe.Connect(name,deadline.Token);LocalAgentPipe.AuthenticateServer(pipe,child.Id+1);});
            await Deny(async()=>{using var pipe=await LocalAgentPipe.Connect(name,deadline.Token);LocalAgentPipe.AuthenticateServer(pipe);});
            bool duplicateServer=false;try{using var other=LocalAgentPipe.CreateServer(name,own,own,true);}catch(Win32Exception){duplicateServer=true;}Check(duplicateServer);
            for(int i=0;i<16;i++){using var abandoned=await LocalAgentPipe.Connect(name,deadline.Token);}
            active=await SessionAgentClient.ConnectTest(name,child.Id,deadline.Token);Check(active.Healthy);
            await Deny(async()=>{await using var duplicate=await SessionAgentClient.ConnectTest(name,child.Id,deadline.Token);});
            await Task.Delay(2200,deadline.Token);Check(active.Healthy&&!active.Completion.IsCompleted);
            await child.StandardInput.WriteLineAsync("INVALIDATE "+Process.GetCurrentProcess().SessionId);await child.StandardInput.FlushAsync();
            await Deny(async()=>await active.Completion.WaitAsync(deadline.Token));Check(!active.Healthy&&!child.HasExited);await active.DisposeAsync();active=null;
            // A new local registration gets a different one-use lease; no network authorization is involved.
            using (var launch = await LocalAgentPipe.Connect(name, deadline.Token))
            {
                await SessionAgentProtocol.Write(launch, new("input-register", Guid.NewGuid().ToString("N")), deadline.Token);
                // A console/test broker must never turn a launch request into SYSTEM execution.
                Check(await launch.ReadAsync(new byte[1], deadline.Token) == 0);
            }
            using (var proof = await LocalAgentPipe.Connect(name, deadline.Token))
            {
                await SessionAgentProtocol.Write(proof, new("locked-console-prove", Guid.NewGuid().ToString("N")), deadline.Token);
                Check(await proof.ReadAsync(new byte[1], deadline.Token) == 0);
            }
            using (var attach = await LocalAgentPipe.Connect(name, deadline.Token))
            {
                // A console/test broker is not the installed LocalSystem broker,
                // so it must refuse the loopback attach authorization verb.
                await SessionAgentProtocol.Write(attach, new("rdp-attach-authorize", Guid.NewGuid().ToString("N"), Process.GetCurrentProcess().SessionId), deadline.Token);
                Check(await attach.ReadAsync(new byte[1], deadline.Token) == 0);
            }
            using(var raw=await LocalAgentPipe.Connect(name,deadline.Token))
            {
                LocalAgentPipe.AuthenticateServer(raw,child.Id);string nonce=Guid.NewGuid().ToString("N");
                await SessionAgentProtocol.Write(raw,new("register",nonce),deadline.Token);var registered=await SessionAgentProtocol.Read(raw,deadline.Token);
                Check(registered.Kind=="registered"&&SessionAgentProtocol.Identifier(registered.Lease));
                var heartbeat=new SessionAgentPacket("heartbeat",nonce,1,registered.Lease);await SessionAgentProtocol.Write(raw,heartbeat,deadline.Token);
                Check(await SessionAgentProtocol.Read(raw,deadline.Token)==heartbeat with{Kind="alive"});
                await SessionAgentProtocol.Write(raw,heartbeat,deadline.Token);
                Check(await SessionAgentProtocol.Read(raw,deadline.Token)==new SessionAgentPacket("stopped",nonce,Lease:registered.Lease));
            }
            await Task.Delay(100,deadline.Token);
            using(var silent=await LocalAgentPipe.Connect(name,deadline.Token))
            {
                string nonce=Guid.NewGuid().ToString("N");await SessionAgentProtocol.Write(silent,new("register",nonce),deadline.Token);var registered=await SessionAgentProtocol.Read(silent,deadline.Token);Check(registered.Kind=="registered");
                var clock=Stopwatch.StartNew();Check(await SessionAgentProtocol.Read(silent,deadline.Token)==new SessionAgentPacket("stopped",nonce,Lease:registered.Lease));Check(clock.Elapsed<TimeSpan.FromSeconds(8));
            }
            await Task.Delay(100,deadline.Token);active=await SessionAgentClient.ConnectTest(name,child.Id,deadline.Token);
            await child.StandardInput.WriteLineAsync("STOP");await child.StandardInput.FlushAsync();
            await Deny(async()=>await active.Completion.WaitAsync(deadline.Token));Check(!active.Healthy);
            await child.WaitForExitAsync(deadline.Token);string output=await logs;string error=await child.StandardError.ReadToEndAsync(deadline.Token);
            Check(child.ExitCode==0&&error.Length==0&&output.Contains("broker_stopped active_agents=0"));
            Check(output.Contains("agent_released")&&!output.Contains(" nonce=")&&!output.Contains(" lease="));
            string foreignName="RelaxDesk.Test."+Guid.NewGuid().ToString("N");
            using(var foreign=Process.Start(ChildProcess.Create(application,"--pipe-contract-server",foreignName,"--owner-sid","S-1-5-21-1-2-3-99999"))??throw new IOException("Foreign-scope broker launch failed"))
            {
                Task<string>? tail=null;
                try
                {
                    Check(await foreign.StandardOutput.ReadLineAsync(deadline.Token)=="BROKER_READY");tail=foreign.StandardOutput.ReadToEndAsync(deadline.Token);
                    await Deny(async()=>{await using var denied=await SessionAgentClient.ConnectTest(foreignName,foreign.Id,deadline.Token);});
                    await foreign.StandardInput.WriteLineAsync("STOP");await foreign.StandardInput.FlushAsync();await foreign.WaitForExitAsync(deadline.Token);
                    string result=await tail;Check(foreign.ExitCode==0&&result.Contains("SecurityException")&&!result.Contains("agent_registered"));
                }
                finally{if(!foreign.HasExited)foreign.Kill(true);await foreign.WaitForExitAsync();if(tail is not null)try{await tail;}catch(Exception){}}
            }
            Console.WriteLine($"PASS {count} real cross-process broker IPC checks: SID/PID/session, protected ACL without client instance rights, server identity, duplicate/replay/silent peers, invalidation, stop and cleanup; console test broker only, no SCM install or capture/input");
            passed=true;
        }
        finally
        {
            if(active is not null)await active.DisposeAsync();if(!child.HasExited)child.Kill(true);await child.WaitForExitAsync();
            if(logs is not null)try{string tail=await logs;if(!passed)Console.Error.WriteLine(tail);}catch(Exception){}
            if(!passed)Console.Error.WriteLine(await child.StandardError.ReadToEndAsync());
        }
    }

    private static async Task VerifyConsoleRecovery(SessionAgentIdentity requester, Action<bool> check)
    {
        foreach (string scenario in new[] { "recover", "initial-handoff", "busy", "unsupported", "already-attached", "occupied", "revoked",
                     "other-console", "other-owner", "cancelled" })
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            uint? console = scenario == "initial-handoff" ? null : scenario == "already-attached" ? requester.SessionId : 1;
            string owner = requester.User;
            int state = scenario == "already-attached" ? 0 : 4;
            int attachments = 0, waits = 0;
            bool enabled = true;
            var platform = new LockedConsoleRecovery.Platform(
                () => console, _ => owner, id => id == requester.SessionId ? state : 1,
                _ => scenario == "occupied",
                (source, target) =>
                {
                    if (source != requester.SessionId || target != 1) throw new IOException("Unexpected attachment route");
                    attachments++;
                    switch (scenario)
                    {
                        case "unsupported":
                            throw new Win32Exception(LockedConsoleRecovery.ConsoleReconnectUnsupported);
                        case "busy" when attachments == 1:
                            throw new Win32Exception(7024);
                        default:
                            console = null;
                            break;
                    }
                },
                _ =>
                {
                    waits++;
                    switch (scenario)
                    {
                        case "initial-handoff":
                            console = waits == 1 ? 1 : requester.SessionId;
                            state = waits == 1 ? 4 : 0;
                            break;
                        case "revoked":
                            enabled = false;
                            break;
                        case "cancelled":
                            cancellation.Cancel();
                            break;
                        case "other-console":
                            console = 3;
                            break;
                        case "other-owner":
                            owner = "S-1-5-21-1-2-3-1002";
                            break;
                    }

                    if (scenario is "recover" or "other-owner" || scenario == "busy" && attachments == 2)
                    {
                        console = requester.SessionId;
                        state = waits >= 2 ? 0 : 2;
                    }
                    return Task.CompletedTask;
                });
            try
            {
                await LockedConsoleRecovery.Recover(requester, platform, () => enabled, () => {}, cancellation.Token);
                check(scenario switch
                {
                    "recover" => attachments == 1 && waits == 2,
                    "initial-handoff" => attachments == 1 && waits == 2,
                    "busy" => attachments == 2 && waits == 2,
                    "already-attached" => attachments == 0 && waits == 0,
                    _ => false
                });
            }
            catch (SecurityException) when (scenario is "occupied" or "revoked" or "other-console" or "other-owner")
            {
                check(scenario == "occupied" ? attachments == 0 : attachments == 1);
            }
            catch (OperationCanceledException) when (scenario == "cancelled")
            {
                check(attachments == 1 && waits == 1);
            }
            catch (Win32Exception error) when (scenario == "unsupported")
            {
                check(error.NativeErrorCode == LockedConsoleRecovery.ConsoleReconnectUnsupported && attachments == 1 && waits == 0);
            }
        }
    }

    private static async Task VerifyLockScreenHandoff(Action<bool> check)
    {
        string pipeName = "RelaxDesk.Test." + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var worker = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task accepting = server.WaitForConnectionAsync(token);
        await worker.ConnectAsync(token);
        await accepting;

        Guid grant = Guid.NewGuid();
        const string display = "all";
        ServiceDesktopFrame[] frames =
        [
            new(1, 1, ServiceDesktopKind.Secure, 1, 1, [1,2,3,4]),
            new(2, 1, ServiceDesktopKind.Secure, 1, 1, [1,2,3,4]),
            new(3, 2, ServiceDesktopKind.Transition, 0, 0, []),
            new(4, 2, ServiceDesktopKind.Default, 0, 0, [])
        ];
        async Task Respond()
        {
            foreach (var frame in frames)
            {
                var request = await Wire.Read(worker, token, 2048);
                check(request == new Packet(ServiceDesktopProtocol.Request, frame.Sequence, Text: display, Origin: grant.ToString("N")));
                await ServiceDesktopProtocol.Write(worker, frame, token);
            }
        }
        Task responses = Respond();
        using var connection = await ServiceDesktopConnection.Initialize(server, grant, display,
            () => throw new IOException("Lock screen transport failed"), true, token);
        using var user = WindowsIdentity.GetCurrent();
        using var inputServer = LocalAgentPipe.CreateAdminServer(grant, user.User!.Value);
        var received = new List<long>();
        async Task ServeInput()
        {
            using var inputPeer = await LocalAgentPipe.ConnectAdmin(grant, token);
            await Wire.Write(inputPeer, new(AdminInputChannel.Ready, Origin: grant.ToString("N")), token);
            await AdminInputChannel.Run(inputPeer, grant, _ => throw new IOException("Unbound input reached the worker"),
                () => {}, token, injectBound: (_, epoch) => received.Add(epoch));
        }
        Task inputWorker = ServeInput();
        await using var input = await AdminInputConnection.Accept(inputServer, grant, Environment.ProcessId, token);
        input.Desktop = connection;
        check(connection.Epoch == 1 && connection.InputEpoch == 0);
        check(!await input.Send(new("move"), token, 1));
        var secure = await connection.Capture(display, token);
        check(secure.Kind == ServiceDesktopKind.Secure && connection.TryConfirmDisplayed(secure.Epoch) && connection.InputEpoch == 1);
        check(await input.Send(new("move"), token, 1));
        var transition = await connection.Capture(display, token);
        check(transition.Kind == ServiceDesktopKind.Transition && connection.InputEpoch == 0 &&
              !connection.TryConfirmDisplayed(1) && !connection.TryConfirmDisplayed(2));
        check(!await input.Send(new("move"), token, 1) && !await input.Send(new("move"), token, 2));
        var unlocked = await connection.Capture(display, token);
        check(unlocked.Kind == ServiceDesktopKind.Default && connection.InputEpoch == 0 &&
              !connection.TryConfirmDisplayed(1) && connection.TryConfirmDisplayed(2) && connection.InputEpoch == 2);
        check(!await input.Send(new("move"), token, 1) && await input.Send(new("move"), token, 2));
        await input.End(token);
        await inputWorker;
        check(received.SequenceEqual([1L, 2L]));
        await responses;
    }
}