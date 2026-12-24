using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Session.Rdp;

namespace RelaxDesk.Session.Broker;

public readonly record struct SignInScope(uint Console, long Logon)
{
    // A failed query is not proof of an empty console. Require both ERROR_NO_TOKEN
    // and a successful empty WTS username query. Bind restart sign-in to one logon.
    public static SignInScope? Read(string owner) => Read(owner, out _);

    internal static SignInScope? Read(string owner, out long? unlocked)
    {
        unlocked = null;
        if (InteractiveSessionLauncher.ReadConsoleSessionId() is not { } id) return null;
        try
        {
            using var token = InteractiveSessionLauncher.QueryInteractiveUserToken(id);
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            long login = LocalAgentPipe.ReadAuthenticationId(token);
            if (login == 0 || identity.User?.Value != owner || !LocalAgentPipe.SessionActive(id) ||
                WindowsSessionTable.ActiveConsoleSessionId != id) return null;
            bool? locked = WindowsSessionTable.ReadLocked(id);
            if (locked == false) unlocked = login;
            return locked == true ? new(id, login) : null;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1008)
        {
            return WindowsSessionTable.EmptyConsole(id) ? new(id, 0) : null;
        }
    }
}

public static class SignInBroker
{
    public static async Task Watch(string owner, Action<string> log, CancellationToken stop)
    {
        if (!InteractiveSessionLauncher.IsLocalSystem()) return;
        var files = new ServiceFilePolicy(ServiceFilePolicy.MachineRoot);
        // A normal signed-in desktop has its own visible Host and stop button.
        // Never reopen the boot endpoint on a subsequent lock of that logon.
        long? handedOff = null;
        SignInScope? Pending()
        {
            var scope = SignInScope.Read(owner, out var unlocked);
            if (unlocked.HasValue) handedOff = unlocked;
            return scope is { } candidate && candidate.Logon != handedOff ? candidate : null;
        }
        var receipt = Path.Combine(files.Root, "broker-install.json");
        DateTime? lastWrite = null;
        BootAccess? cached = null;
        BootAccess? Current(bool force = false)
        {
            var stamp = File.GetLastWriteTimeUtc(receipt);
            if (!force && stamp == lastWrite) return cached;
            cached = files.ReadState() is { Ready: true, PendingDelete: false } state &&
                state.Owner == owner && files.ReleasePath(state.Current).Equals(
                    Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)
                ? state.Boot : null;
            lastWrite = stamp;
            return cached;
        }
        int failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (Current() is { SignIn: true } access && access.HasActiveDevice() && Pending() is { } scope &&
                    (scope.Logon == 0 || access.LockScreen))
                {
                    if (!access.SamePolicy(Current(true))) continue;
                    if (MachineServiceSetup.Inspect(owner) is not { Installed: true, State: 4, Startup: 2, PendingDelete: false })
                        throw new SecurityException("Sign-in requires automatic service startup");
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var enrolled = lastWrite;
                    bool StillAllowed() => SignInScope.Read(owner) == scope &&
                        File.GetLastWriteTimeUtc(receipt) == enrolled && files.ReadState() is
                            { Ready: true, PendingDelete: false } live && live.Owner == owner && access.SamePolicy(live.Boot);
                    var run = Serve(owner, files, access, scope, StillAllowed, log, lifetime.Token);
                    try
                    {
                        while (!stop.IsCancellationRequested && !run.IsCompleted && access.HasActiveDevice() && Pending() == scope && File.GetLastWriteTimeUtc(receipt) == lastWrite)
                            await Task.WhenAny(run, Task.Delay(750, stop));
                    }
                    finally { await lifetime.CancelAsync(); await run; }
                }
                failures = 0;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (failures == 0) log($"signin_ended type={error.GetType().Name} hresult=0x{error.HResult:X8}");
                failures = Math.Min(failures + 1, 4);
            }
            await Task.Delay(TimeSpan.FromSeconds(1 << Math.Max(1, failures)), stop);
        }
    }

    private static async Task Serve(string owner, ServiceFilePolicy files, BootAccess access, SignInScope scope,
        Func<bool> allowed, Action<string> log, CancellationToken ct)
    {
        Guid id = Guid.NewGuid();
        using var pipe = LocalAgentPipe.BootServer(id);
        using var child = InteractiveSessionLauncher.LaunchSignInListener(id);
        Process? worker = null;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.WaitForConnectionAsync(startup.Token);
            if (await Wire.Read(pipe, startup.Token, 2048) != new Packet("signin-open")) throw new SecurityException();
            LocalAgentPipe.RequireChild(pipe, child);
            if (!allowed()) return;
            var bytes = SystemEnvelope.Open(files.ReadBootSecret(access.Id));
            try
            {
                await Wire.Write(pipe, new("signin-profile", Text: JsonSerializer.Serialize(access), Data: bytes), startup.Token);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            if (await Wire.Read(pipe, startup.Token, 2048) != new Packet("signin-listening")) throw new IOException();
            log($"signin_listening console={scope.Console} port={access.Port}");
            var request = await Wire.Read(pipe, ct, 2048);
            while (request == new Packet("signin-rejected"))
            {
                log("signin_rejected");
                request = await Wire.Read(pipe, ct, 2048);
            }
            if (request.DeviceKey is not { Length: > 0 and <= 160 } key || request != new Packet("signin-device", DeviceKey: key)
                || !allowed()) throw new SecurityException();
            var peer = new SessionAgentIdentity(owner, scope.Console, child.Id);
            var challenge = new LockedConsoleChallenge(peer, key, access.Pin, TimeProvider.System);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await Wire.Write(pipe, new("signin-challenge", Data: challenge.Nonce), deadline.Token);
            var proof = await Wire.Read(pipe, deadline.Token, 2048);
            if (proof.Data is not { Length: 64 } signature || !Guid.TryParseExact(proof.Origin, "N", out Guid grant) ||
                proof != new Packet("signin-proof", Data: signature, Origin: proof.Origin) ||
                !challenge.TryVerify(peer, signature, access.Allows)) throw new SecurityException();
            string image = ServiceDeploymentTrust.ResolveElevatedInput(owner);
            var launch = new AdminInputLaunchRequest(grant, child.Id, owner, ServiceDesktopProtocol.ConsolePrimary);
            if (!allowed() || child.HasExited) return;
            uint pid = InteractiveSessionLauncher.LaunchInConsoleSession(image,
                $"--signin-input {scope.Logon} " + string.Join(" ", launch.Arguments().Select(SessionBrokerServer.QuoteArgument)), scope.Console);
            worker = Process.GetProcessById(checked((int)pid));
            _ = worker.Handle;
            await Wire.Write(pipe, new("signin-worker", pid, Revision: scope.Console, Text: image), deadline.Token);
            using var publicKey = RelaxDesk.Core.Connection.DeviceIdentity.Import(key);
            string fingerprint = RelaxDesk.Core.Connection.DeviceIdentity.Fingerprint(publicKey);
            log($"signin_authorized device={fingerprint[^8..]} console={scope.Console} worker={pid}");
            var finished = Task.WhenAny(worker.WaitForExitAsync(ct), child.WaitForExitAsync(ct));
            while (!ct.IsCancellationRequested && !finished.IsCompleted && access.Allows(fingerprint))
                await Task.WhenAny(finished, Task.Delay(500, ct));
        }
        finally
        {
            pipe.Dispose();
            try { await Stop(child); }
            finally { if (worker is not null) await Stop(worker); }
            if (worker is not null) log($"signin_closed console={scope.Console}");
        }

        static async Task Stop(Process process)
        {
            using (process)
            {
                if (process.HasExited) return;
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (TimeoutException) { if (!process.HasExited) process.Kill(); }
            }
        }
    }
}
