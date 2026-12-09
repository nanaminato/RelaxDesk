namespace RelaxDesk.Core.Session;

/// <summary>Windows terminal services connection states (WTS_CONNECTSTATE_CLASS).</summary>
public enum WtsConnectState
{
    Active = 0, Connected = 1, ConnectQuery = 2, Shadow = 3, Disconnected = 4,
    Idle = 5, Listen = 6, Reset = 7, Down = 8, Init = 9
}

/// <summary>One Windows session as reported by WTS. User SID is optional because it needs LocalSystem.</summary>
public sealed record WindowsSessionEntry(uint SessionId, string? UserSid, string? UserName, WtsConnectState State,
    bool? Locked = null, int? ProtocolType = null, string? ClientName = null)
{
    // WTSClientProtocolType: 0 console, 2 RDP.
    public bool IsRemote => ProtocolType == 2;
}

public sealed record WindowsSessionInventory(uint ConsoleSessionId, IReadOnlyList<WindowsSessionEntry> Sessions,
    int? RdpListenerPort = null)
{
    public WindowsSessionEntry? Find(uint sessionId) => Sessions.FirstOrDefault(entry => entry.SessionId == sessionId);
    public IEnumerable<WindowsSessionEntry> OwnedBy(string? userSid)
    {
        if (string.IsNullOrEmpty(userSid)) yield break;
        foreach (var entry in Sessions)
            if (string.Equals(entry.UserSid, userSid, StringComparison.OrdinalIgnoreCase)) yield return entry;
    }
}

public enum SessionAttachmentKind { Console, RdpLoopback }
public enum SessionAttachmentAction { Available, AttachRdp, Refused }

public sealed record SessionAttachmentDecision(SessionAttachmentAction Action, SessionAttachmentKind? Provider, string Reason)
{
    public bool Granted => Action != SessionAttachmentAction.Refused;
}

/// <summary>
/// Machine-scope authorization for reconnecting one explicitly approved Windows
/// session through a local RDP connection. RelaxDesk device trust is not a
/// Windows logon authorization; this policy is separate and opt-in.
/// </summary>
public sealed record RdpSessionAttachmentPolicy(bool Enabled, string OwnerSid, uint? SessionId = null)
{
    public const int DefaultRdpPort = 3389;
}

/// <summary>
/// Pure routing decision: which provider may serve the requesting Windows
/// session. The console provider stays the default; an RDP loopback attachment
/// is only allowed for a disconnected session owned by the policy user while a
/// different user keeps the physical console.
/// </summary>
public static class SessionAttachmentPlanner
{
    public static SessionAttachmentDecision Decide(RdpSessionAttachmentPolicy policy, string? requesterSid,
        uint requesterSession, WindowsSessionInventory snapshot)
    {
        if (!policy.Enabled) return Refuse("rdp-attachment-disabled");
        if (string.IsNullOrEmpty(policy.OwnerSid) || !string.Equals(policy.OwnerSid, requesterSid, StringComparison.OrdinalIgnoreCase))
            return Refuse("rdp-attachment-owner-mismatch");
        if (policy.SessionId is { } pinned && pinned != requesterSession) return Refuse("rdp-attachment-session-mismatch");
        if (requesterSession is 0 or uint.MaxValue) return Refuse("rdp-attachment-session-invalid");
        if (snapshot.ConsoleSessionId == requesterSession) return Refuse("rdp-attachment-console-session");
        if (snapshot.Find(requesterSession) is not { } target) return Refuse("rdp-attachment-session-missing");
        if (target.UserSid is not null && !Same(target.UserSid, requesterSid)) return Refuse("rdp-attachment-session-owner-mismatch");
        // One Windows logon may only own one session here. A second session for
        // the same account makes "reconnect the original desktop" ambiguous and
        // would attach the wrong desktop.
        if (snapshot.Sessions.Any(entry => entry.SessionId != requesterSession && Same(entry.UserSid, requesterSid)))
            return Refuse("rdp-attachment-duplicate-session");
        return target.State switch
        {
            WtsConnectState.Active => new(SessionAttachmentAction.Available, SessionAttachmentKind.RdpLoopback, "session-active"),
            WtsConnectState.Disconnected when snapshot.RdpListenerPort is > 0 and <= 65535 =>
                new(SessionAttachmentAction.AttachRdp, SessionAttachmentKind.RdpLoopback, "session-disconnected"),
            WtsConnectState.Disconnected => Refuse("rdp-listener-unavailable"),
            _ => Refuse("rdp-attachment-state-" + (int)target.State)
        };
    }

    private static SessionAttachmentDecision Refuse(string reason) => new(SessionAttachmentAction.Refused, null, reason);
    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Post-attachment invariants: only the approved session may change, the
/// physical console must keep its owner, and no duplicate session for the same
/// Windows logon may appear.
/// </summary>
public static class SessionAttachmentVerifier
{
    public static IReadOnlyList<string> Compare(WindowsSessionInventory before, WindowsSessionInventory after, uint targetSession)
    {
        var problems = new List<string>();
        var target = after.Find(targetSession);
        if (target is null) problems.Add("target-session-missing");
        else if (target.State != WtsConnectState.Active) problems.Add("target-session-state-" + (int)target.State);
        if (after.ConsoleSessionId != before.ConsoleSessionId) problems.Add("console-session-changed");
        foreach (var entry in before.Sessions)
        {
            if (entry.SessionId == targetSession) continue;
            var current = after.Find(entry.SessionId);
            if (current is null) { problems.Add("session-removed:" + entry.SessionId); continue; }
            if (current.State != entry.State) problems.Add($"session-state-changed:{entry.SessionId}:{(int)entry.State}->{(int)current.State}");
            if (!string.Equals(current.UserSid, entry.UserSid, StringComparison.OrdinalIgnoreCase))
                problems.Add("session-owner-changed:" + entry.SessionId);
        }
        foreach (var created in after.Sessions.Where(entry => before.Find(entry.SessionId) is null))
            problems.Add("session-created:" + created.SessionId);
        string? owner = target?.UserSid ?? before.Find(targetSession)?.UserSid;
        if (owner is not null && after.Sessions.Count(entry => string.Equals(entry.UserSid, owner, StringComparison.OrdinalIgnoreCase)) > 1)
            problems.Add("duplicate-owner-session");
        return problems;
    }
}
