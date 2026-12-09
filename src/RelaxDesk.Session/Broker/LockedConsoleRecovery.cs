using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Session.Broker;

internal sealed class LockedConsoleOccupiedException() : SecurityException("Another Windows session owns the active console");

internal static class LockedConsoleRecovery
{
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool QuerySession(nint server, uint session, int info, out nint value, out uint bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint value);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSConnectSessionW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConnectSession(uint source, uint destination, string password, bool wait);
    [DllImport("sas.dll")]
    private static extern void SendSAS(bool asUser);

    private static readonly SemaphoreSlim RecoveryGate = new(1);
    internal const int ConsoleReconnectUnsupported = 7042;
    private const int TerminalBusy = 7024;
    internal enum Action { AlreadyAttached, Attach }

    internal sealed record Platform(Func<uint?> Console, Func<uint, string?> Owner, Func<uint, int?> State,
        Func<uint, bool?> Occupied, System.Action<uint, uint> Attach, Func<CancellationToken, Task> Wait);

    internal static Action Decide(SessionAgentIdentity requester, string? sessionOwner, uint console, int? sourceState,
        int? destinationState, bool? destinationOccupied)
    {
        if (sessionOwner != requester.User || requester.SessionId is 0 or uint.MaxValue || console is 0 or uint.MaxValue)
            throw new SecurityException("Locked console recovery session identity is unavailable");
        if (requester.SessionId == console && sourceState == 0) return Action.AlreadyAttached;
        if (requester.SessionId != console && sourceState == 4 && destinationOccupied == true)
            throw new LockedConsoleOccupiedException();
        if (requester.SessionId != console && sourceState == 4 && destinationState is 0 or 1 && destinationOccupied == false)
            return Action.Attach;
        throw new SecurityException("Locked console recovery would switch an occupied or unavailable terminal");
    }

    internal static async Task Recover(NamedPipeServerStream pipe, AuthenticatedAgent peer,
        Func<bool> policyStillEnabled, CancellationToken ct)
    {
        peer.EnsureSession(allowDisconnected: true);
        pipe.RunAsClient(() => LocalAgentPipe.RequireOrdinaryImpersonation(peer));
        void Attach(uint source, uint console) => pipe.RunAsClient(() =>
        {
            // Windows applies Connect access using the same ordinary requester.
            LocalAgentPipe.RequireOrdinaryImpersonation(peer);
            ct.ThrowIfCancellationRequested();
            if (!ConnectSession(source, console, string.Empty, wait: false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        });
        var platform = new Platform(InteractiveSessionLauncher.ReadConsoleSessionId, _ => ReadMatchingOwner(peer), ReadState,
            ReadOccupied, Attach, token => Task.Delay(150, token));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        if (!await RecoveryGate.WaitAsync(0, deadline.Token))
            throw new IOException("Another console recovery is already in progress");
        try { await Recover(peer.Identity, platform, policyStillEnabled, peer.EnsureAlive, deadline.Token); }
        finally { RecoveryGate.Release(); }
    }

    internal static async Task Recover(SessionAgentIdentity requester, Platform platform,
        Func<bool> policyStillEnabled, System.Action checkRequester, CancellationToken ct)
    {
        uint source = requester.SessionId;
        CheckRequest();
        uint? availableConsole = platform.Console();
        while (availableConsole is null)
        {
            await platform.Wait(ct);
            CheckRequest();
            availableConsole = platform.Console();
        }
        uint console = availableConsole.Value;
        Action Inspect() => Decide(requester, platform.Owner(source), console, platform.State(source),
            console == source ? null : platform.State(console), console == source ? null : platform.Occupied(console));
        if (Inspect() == Action.AlreadyAttached) return;

        // Revalidate the complete route before any retry. A successful native
        // submission is observed below, never submitted a second time.
        for (int attempts = 1; ; attempts++)
        {
            CheckRequest();
            uint? current = platform.Console();
            if (current == source && platform.State(source) == 0 && platform.Owner(source) == requester.User)
                return;
            if (current != console || Inspect() != Action.Attach)
                throw new SecurityException("Locked console recovery state changed");
            CheckRequest();
            try { platform.Attach(source, console); break; }
            catch (Win32Exception error) when (error.NativeErrorCode == TerminalBusy && attempts < 3)
            { await platform.Wait(ct); }
        }
        while (true)
        {
            CheckRequest();
            uint? attached = platform.Console();
            if (attached == source && platform.State(source) == 0)
            {
                if (platform.Owner(source) != requester.User)
                    throw new SecurityException("Recovered console account changed");
                return;
            }
            // WTS returns no console ID during the terminal handoff.
            if (attached is not null && attached != console && attached != source)
                throw new SecurityException("Another session acquired the console during recovery");
            await platform.Wait(ct);
        }

        void CheckRequest()
        {
            ct.ThrowIfCancellationRequested();
            if (!policyStillEnabled()) throw new SecurityException("Locked console recovery was revoked");
            checkRequester();
        }
    }

    private static string? ReadMatchingOwner(AuthenticatedAgent peer)
    {
        if (peer.AuthenticationId is not { } authenticationId) return null;
        using var token = InteractiveSessionLauncher.QueryInteractiveUserToken(peer.Identity.SessionId);
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        return LocalAgentPipe.MatchesInteractiveLogon(token, authenticationId) ? identity.User?.Value : null;
    }

    internal static bool IsOriginalConsole(AuthenticatedAgent peer) =>
        InteractiveSessionLauncher.ReadConsoleSessionId() == peer.Identity.SessionId &&
        ReadMatchingOwner(peer) == peer.Identity.User;

    private static int? ReadState(uint session)
    {
        nint value = 0;
        try { return QuerySession(0, session, 8, out value, out uint bytes) && value != 0 && bytes == 4 ? Marshal.ReadInt32(value) : null; }
        finally { if (value != 0) WTSFreeMemory(value); }
    }

    private static bool? ReadOccupied(uint session)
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

    internal static bool TrySendSecureAttention(NamedPipeServerStream pipe, AuthenticatedAgent peer)
    {
        uint session = peer.Identity.SessionId;
        if (!IsOriginalConsole(peer) || !IsLocked(session))
            return false;
        pipe.RunAsClient(() =>
        {
            LocalAgentPipe.RequireOrdinaryImpersonation(peer);
            SendSAS(true);
        });
        return true;
    }

    private static bool IsLocked(uint session)
    {
        nint value = 0;
        try
        {
            return QuerySession(0, session, 25, out value, out uint bytes) && value != 0 && bytes >= 20 &&
                Marshal.ReadInt32(value) == 1 && unchecked((uint)Marshal.ReadInt32(value, 8)) == session &&
                Marshal.ReadInt32(value, 12) == 0 && Marshal.ReadInt32(value, 16) == 0;
        }
        finally { if (value != 0) WTSFreeMemory(value); }
    }
}
