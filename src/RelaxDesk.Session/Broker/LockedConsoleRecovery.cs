using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using RelaxDesk.Core;

namespace RelaxDesk.Session;

internal static class LockedConsoleRecovery
{
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    static extern bool QuerySession(nint server, uint session, int info, out nint value, out uint bytes);
    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(nint value);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSConnectSessionW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConnectSession(uint source, uint destination, string password, bool wait);

    internal enum Action { AlreadyAttached, Attach }

    internal static Action Decide(SessionAgentIdentity requester, string? sessionOwner, uint console, int? sourceState,
        int? destinationState, bool? destinationOccupied)
    {
        if (sessionOwner != requester.User || requester.SessionId is 0 or uint.MaxValue || console is 0 or uint.MaxValue)
            throw new SecurityException("Locked console recovery session identity is unavailable");
        if (requester.SessionId == console && sourceState == 0) return Action.AlreadyAttached;
        if (requester.SessionId != console && sourceState == 4 && destinationState is 0 or 1 && destinationOccupied == false)
            return Action.Attach;
        throw new SecurityException("Locked console recovery would switch an occupied or unavailable terminal");
    }

    internal static async Task Recover(NamedPipeServerStream pipe, AuthenticatedAgent peer,
        Func<bool> policyStillEnabled, CancellationToken ct)
    {
        uint source = peer.Identity.SessionId;
        uint console = InteractiveSessionLauncher.ActiveConsoleSessionId();
        Action Inspect() => Decide(peer.Identity, ReadOwner(source), console, ReadState(source),
            console == source ? null : ReadState(console), console == source ? null : ReadOccupied(console));

        ct.ThrowIfCancellationRequested();
        if (!policyStillEnabled()) throw new SecurityException("Locked console recovery was revoked");
        peer.EnsureSession(allowDisconnected: true);
        pipe.RunAsClient(() => LocalAgentPipe.RequireOrdinaryImpersonation(peer.Identity.User));
        if (Inspect() == Action.AlreadyAttached) return;

        // Re-read both session roles at the operating-system boundary. Make the
        // request under the ordinary coordinator's authenticated token so
        // Windows applies its own Connect access check to the destination.
        if (InteractiveSessionLauncher.ActiveConsoleSessionId() != console || Inspect() != Action.Attach ||
            !policyStillEnabled())
            throw new SecurityException("Locked console recovery state changed");
        pipe.RunAsClient(() =>
        {
            LocalAgentPipe.RequireOrdinaryImpersonation(peer.Identity.User);
            ct.ThrowIfCancellationRequested();
            if (!ConnectSession(source, console, string.Empty, wait: false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        });

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (!policyStillEnabled()) throw new SecurityException("Locked console recovery was revoked");
            peer.EnsureSession(allowDisconnected: true);
            if (InteractiveSessionLauncher.ActiveConsoleSessionId() == source && ReadState(source) == 0)
            {
                if (ReadOwner(source) != peer.Identity.User)
                    throw new SecurityException("Recovered console account changed");
                return;
            }
            await Task.Delay(150, deadline.Token);
        }
    }

    static string? ReadOwner(uint session)
    {
        using var token = InteractiveSessionLauncher.QueryInteractiveUserToken(session);
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        return identity.User?.Value;
    }

    static int? ReadState(uint session)
    {
        nint value = 0;
        try { return QuerySession(0, session, 8, out value, out uint bytes) && value != 0 && bytes == 4 ? Marshal.ReadInt32(value) : null; }
        finally { if (value != 0) WTSFreeMemory(value); }
    }

    static bool? ReadOccupied(uint session)
    {
        nint value = 0;
        try
        {
            if (!QuerySession(0, session, 5, out value, out uint bytes) || value == 0 ||
                bytes is < 2 or > 1024 || bytes % 2 != 0 || Marshal.ReadInt16(value, (int)bytes - 2) != 0)
                return null;
            return bytes != 2 || Marshal.ReadInt16(value) != 0;
        }
        finally { if (value != 0) WTSFreeMemory(value); }
    }
}
