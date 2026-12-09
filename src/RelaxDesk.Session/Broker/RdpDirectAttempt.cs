using System.Net;
using RelaxDesk.Session.Rdp;

namespace RelaxDesk.Session.Broker;

internal sealed class RdpDirectAttempt(string id, AuthenticatedAgent requester, uint console, IPEndPoint originalPeer, Action checkPolicy)
{
    public const int WindowMilliseconds = 18000;
    public string Id { get; } = id;
    public long ExpiresAt { get; } = Environment.TickCount64 + WindowMilliseconds;
    public TaskCompletionSource<bool> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public uint Session => requester.Identity.SessionId;
    public bool Consumed => Volatile.Read(ref _consumed) != 0;
    private int _consumed;

    public bool Valid
    {
        get
        {
            if (Outcome.Task.IsCompleted || Environment.TickCount64 >= ExpiresAt ||
                WindowsSessionTable.ActiveConsoleSessionId != console) return false;
            try
            {
                requester.EnsureSession(allowDisconnected: true);
                if (WindowsSessionTable.ReadSessionSid(Session) != requester.Identity.User) return false;
                checkPolicy();
                return true;
            }
            catch (Exception e) when (e is IOException or System.Security.SecurityException or UnauthorizedAccessException)
            { return false; }
        }
    }

    public bool Consume(AuthenticatedAgent shell) =>
        shell.Identity.SessionId == Session && shell.Identity.User == requester.Identity.User &&
        shell.AuthenticationId == requester.AuthenticationId && Valid && LocalAgentPipe.SessionActive(Session) &&
        originalPeer.Equals(WindowsSessionTable.ReadRdpPeer(Session)) &&
        Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
}
