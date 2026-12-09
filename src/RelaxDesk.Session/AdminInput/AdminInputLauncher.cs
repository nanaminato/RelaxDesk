using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.Session.AdminInput;

public sealed class AdminInputDeploymentException(Exception cause) : IOException("Administrator input deployment unavailable", cause);

public static class AdminInputLauncher
{
    public static Task<AdminInputConnection> StartService(Guid grant, string display, CancellationToken cancellation)
        => StartService(grant, _ => Task.FromResult(display), null, cancellation);

    public static Task<AdminInputConnection> StartLockedConsole(Guid grant, Func<CancellationToken, Task<string>> selectDisplay,
        string deviceKey, string tlsFingerprint, Func<byte[], CancellationToken, Task<byte[]>> prove,
        Guid policyRevision, CancellationToken cancellation)
        => StartService(grant, selectDisplay, (choose, token) => SessionAgentClient.ConnectLockedConsoleInput(
            grant, deviceKey, tlsFingerprint, prove, choose, policyRevision, token), cancellation);

    private static async Task<AdminInputConnection> StartService(Guid grant, Func<CancellationToken, Task<string>> selectDisplay,
        Func<Func<CancellationToken, Task<string>>, CancellationToken, Task<SessionAgentClient>>? connectLockedConsole, CancellationToken cancellation)
    {
        using var ownerIdentity = WindowsIdentity.GetCurrent();
        string owner = ownerIdentity.User?.Value ?? throw new IOException("Interactive owner SID unavailable");
        string executable = ServiceDeploymentTrust.ResolveElevatedInput(owner);
        var server = LocalAgentPipe.CreateAdminServer(grant, owner);
        System.IO.Pipes.NamedPipeServerStream? desktopServer = null;
        SessionAgentClient? lease = null;
        AdminInputConnection? input = null;
        try
        {
            desktopServer = LocalAgentPipe.CreateDesktopServer(grant, owner);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            string? display = null;
            async Task<string> ChooseDisplay(CancellationToken ct) => display ??= await selectDisplay(ct);
            lease = connectLockedConsole is null
                ? await SessionAgentClient.ConnectInput(new(grant, Environment.ProcessId, owner, await ChooseDisplay(deadline.Token)), deadline.Token)
                : await connectLockedConsole(ChooseDisplay, deadline.Token);
            input = await AdminInputConnection.Accept(server, grant, lease.InputWorkerPid, deadline.Token,
                executable, systemWorker: true);
            input.Desktop = await ServiceDesktopConnection.Accept(desktopServer, grant, lease.InputWorkerPid!.Value,
                executable, await ChooseDisplay(deadline.Token), input.FailDesktop, deadline.Token, lockedConsole: connectLockedConsole is not null);
            input.LockedConsole = connectLockedConsole is not null;
            input.BindServiceLease(lease);
            lease = null;
            return input;
        }
        catch
        {
            server.Dispose();
            desktopServer?.Dispose();
            if (input is not null) await input.DisposeAsync();
            if (lease is not null) await lease.DisposeAsync();
            throw;
        }
    }

    public static void CheckScheduledDeployment(string owner)
    {
        string executable = ServiceDeploymentTrust.ResolveElevatedInput(owner);
        new AdminInputTask().CheckReady(executable, owner);
    }

    public static async Task<AdminInputConnection> StartScheduled(Guid grant, string display, string fingerprint,
        CancellationToken cancellation)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string owner = identity.User?.Value ?? throw new IOException("Interactive owner SID unavailable");
        using var coordinator = Process.GetCurrentProcess();
        int sessionId = coordinator.SessionId;
        var request = new AdminInputLaunchRequest(grant, coordinator.Id, owner, display);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var startupToken = startup.Token;
        var server = LocalAgentPipe.CreateAdminServer(grant, owner);
        try
        {
            using var revoked = startupToken.Register(server.Dispose);
            string executable;
            try
            {
                executable = ServiceDeploymentTrust.ResolveElevatedInput(owner);
                var task = Task.Run(() =>
                {
                    startupToken.ThrowIfCancellationRequested();
                    new AdminInputTask().Run(executable, request, fingerprint, sessionId);
                }, startupToken);
                try { await task.WaitAsync(startupToken); }
                catch (OperationCanceledException)
                {
                    _ = task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    throw;
                }
            }
            catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException or InvalidDataException or COMException)
            {
                throw new AdminInputDeploymentException(error);
            }
            return await AdminInputConnection.Accept(server, grant, null, startupToken, executable, owner);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    internal static async Task<AdminInputConnection> Start(Guid grant, string display, string owner,
        Func<string, string> resolve, Func<ProcessStartInfo, Process?> launch, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var request = new AdminInputLaunchRequest(grant, Environment.ProcessId, owner, display);
        owner = request.Owner;
        string executable;
        try { executable = resolve(owner); }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException or InvalidDataException)
        { throw new AdminInputDeploymentException(error); }
        cancellation.ThrowIfCancellationRequested();
        var start = CreateStartInfo(executable, request);
        var server = LocalAgentPipe.CreateAdminServer(grant, owner);
        try
        {
            // Close the rendezvous immediately if the approval is revoked while
            // Windows is still displaying its local consent prompt.
            using var revoked = cancellation.Register(server.Dispose);
            using var process = await WaitForLaunch(Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                return launch(start);
            }, cancellation), cancellation)
                ?? throw new IOException("Administrator input worker did not launch");
            cancellation.ThrowIfCancellationRequested();
            return await AdminInputConnection.Accept(server, grant, process.Id, cancellation, executable);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            server.Dispose();
            throw new OperationCanceledException("Local administrator elevation was cancelled", error);
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    private static async Task<Process?> WaitForLaunch(Task<Process?> launch, CancellationToken cancellation)
    {
        try { return await launch.WaitAsync(cancellation); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // ShellExecute may stay in Windows consent after the session ends.
            // A late worker cannot attach once the caller closes its pipe.
            _ = launch.ContinueWith(static completed =>
            {
                if (completed.IsCompletedSuccessfully) completed.Result?.Dispose();
                else _ = completed.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static ProcessStartInfo CreateStartInfo(string executable, AdminInputLaunchRequest request)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (string argument in request.Arguments()) start.ArgumentList.Add(argument);
        return start;
    }
}
