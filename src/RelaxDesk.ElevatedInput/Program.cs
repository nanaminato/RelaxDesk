using System.Security;
using RelaxDesk.Core.Protocol;
using RelaxDesk.ElevatedInput;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Session.Broker;
using RelaxDesk.Session.Deployment;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;

long login = 0;
bool signIn = args is ["--signin-input", var instance, ..] && long.TryParse(instance, out login);
if (signIn) args = args[1..];
bool lockedConsole = signIn || args is ["--locked-console-input", ..];
bool serviceInput = lockedConsole || args is ["--service-input", ..];
if (serviceInput) args = args[1..];
string? fingerprint = args is ["--local-consent", var device, ..] ? device : null;
if (fingerprint is not null && !LocalConnectionConsent.ValidFingerprint(fingerprint)) return 2;
var request = AdminInputLaunchRequest.Parse(fingerprint is null ? args : args[2..]);
if (request is null) return 2;

try { if (serviceInput) WindowsInputPrivilege.EnsureSystemInputProcess(); else WindowsInputPrivilege.EnsureElevatedProcess(); }
catch (IOException) { return 4; }

try
{
    string installed = ServiceDeploymentTrust.ResolveElevatedInput(request.Owner);
    if (!string.Equals(Environment.ProcessPath, installed, StringComparison.OrdinalIgnoreCase))
        return 3;
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var pipe = await LocalAgentPipe.ConnectAdmin(request.Grant, startup.Token);
    void Authenticate(System.IO.Pipes.NamedPipeClientStream channel)
    {
        if (signIn) LocalAgentPipe.RequireSignInCoordinator(channel, request.CoordinatorPid);
        else LocalAgentPipe.AuthenticateAdminCoordinator(channel, request.CoordinatorPid, request.Owner);
    }
    Authenticate(pipe);
    if (fingerprint is not null && !LocalConnectionConsent.Confirm(fingerprint, pipe.SafePipeHandle))
    {
        using var rejected = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Wire.Write(pipe, new("admin-input-consent-denied", Origin: request.Grant.ToString("N")), rejected.Token);
        return 5;
    }
    // Readiness comes from the worker after it checks the administrator token
    // and the interactive desktop.
    if (serviceInput)
    {
        using var desktop = await LocalAgentPipe.ConnectDesktop(request.Grant, startup.Token);
        Authenticate(desktop);
        uint? lockedConsoleSession = lockedConsole ? InteractiveSessionLauncher.ActiveConsoleSessionId() : null;
        if (lockedConsole && !signIn && !ServiceDeploymentTrust.IsLockedConsoleAccessEnabled(request.Owner))
            return 3;
        bool reportPrimary = lockedConsole && request.Display == ServiceDesktopProtocol.ConsolePrimary;
        if (signIn && (!reportPrimary || !ServiceDeploymentTrust.SignInEnabled(request.Owner, login != 0))) return 3;
        var scope = new SignInScope(lockedConsoleSession ?? 0, login);
        await ServiceDesktopWorker.Run(pipe, desktop, request.Grant,
            () => reportPrimary ? new WindowsDisplaySelection(WindowsDisplays.Enumerate(false), null) : new WindowsDisplaySelection(request.Display),
            CancellationToken.None, ServiceWorkerDiagnostics.Message, lockedConsoleSession, reportPrimary,
            signIn ? () => SignInScope.Read(request.Owner) == scope : null);
    }
    else await ElevatedInputWorker.Run(pipe, request.Grant, () => new WindowsDisplaySelection(request.Display), CancellationToken.None);
    return 0;
}
catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException or
    System.ComponentModel.Win32Exception or ArgumentException or InvalidDataException or OperationCanceledException)
{
    if(serviceInput)ServiceWorkerDiagnostics.Record("session",error);
    return 3;
}
