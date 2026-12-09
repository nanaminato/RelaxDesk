using RelaxDesk.Core.Session;

namespace RelaxDesk.Tests.Session;

static class SessionAttachmentChecks
{
    private const string Owner = "S-1-5-21-1-2-3-1001", Other = "S-1-5-21-1-2-3-1002";

    public static async Task Run()
    {
        int count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            count++;
        }

        var policy = new RdpSessionAttachmentPolicy(true, Owner);
        // A disconnected session owned by the policy user, while another account
        // holds the physical console, is the only attachable shape.
        var snapshot = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Disconnected));
        var decision = SessionAttachmentPlanner.Decide(policy, Owner, 4, snapshot);
        Check(decision.Action == SessionAttachmentAction.AttachRdp && decision.Provider == SessionAttachmentKind.RdpLoopback, "disconnected target must attach over RDP loopback");
        Check(decision.Reason == "session-disconnected", "attach reason");

        // An active target already has a display; nothing may be reconnected.
        var active = SessionAttachmentPlanner.Decide(policy, Owner, 4, Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Active)));
        Check(active.Action == SessionAttachmentAction.Available, "active target is already available");

        // Policy gates.
        Check(SessionAttachmentPlanner.Decide(policy with { Enabled = false }, Owner, 4, snapshot).Reason == "rdp-attachment-disabled", "policy off");
        Check(SessionAttachmentPlanner.Decide(policy with { OwnerSid = Other }, Owner, 4, snapshot).Reason == "rdp-attachment-owner-mismatch", "owner policy mismatch");
        Check(SessionAttachmentPlanner.Decide(policy with { SessionId = 5 }, Owner, 4, snapshot).Reason == "rdp-attachment-session-mismatch", "pinned session mismatch");

        // The physical console session is never attached, even if it belongs to the policy user.
        var consoleOwner = Snapshot(console: 4, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Disconnected));
        Check(SessionAttachmentPlanner.Decide(policy, Owner, 4, consoleOwner).Reason == "rdp-attachment-console-session", "console session refused");

        // Another account's session is refused even when the requested id exists.
        var foreign = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (2, Other, WtsConnectState.Disconnected), (4, Owner, WtsConnectState.Disconnected));
        Check(SessionAttachmentPlanner.Decide(policy, Owner, 2, foreign).Reason == "rdp-attachment-session-owner-mismatch", "foreign session refused");

        // A missing session or a second session for the same logon is ambiguous.
        Check(SessionAttachmentPlanner.Decide(policy, Owner, 5, snapshot).Reason == "rdp-attachment-session-missing", "missing session refused");
        var duplicate = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Disconnected), (5, Owner, WtsConnectState.Active));
        Check(SessionAttachmentPlanner.Decide(policy, Owner, 4, duplicate).Reason == "rdp-attachment-duplicate-session", "duplicate logon session refused");

        // No RDP listener means the provider cannot be used; fail closed.
        var noListener = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Disconnected)) with { RdpListenerPort = null };
        Check(SessionAttachmentPlanner.Decide(policy, Owner, 4, noListener).Reason == "rdp-listener-unavailable", "missing RDP listener refused");

        // States other than disconnected never trigger an attach.
        foreach (var state in new[] { WtsConnectState.Connected, WtsConnectState.ConnectQuery, WtsConnectState.Shadow, WtsConnectState.Idle, WtsConnectState.Reset, WtsConnectState.Down, WtsConnectState.Init })
            Check(SessionAttachmentPlanner.Decide(policy, Owner, 4, Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, state))).Reason.StartsWith("rdp-attachment-state-", StringComparison.Ordinal), "non-disconnected state refused");

        // Verification: healthy attach changes only the target.
        var before = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Disconnected));
        var after = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Active));
        Check(SessionAttachmentVerifier.Compare(before, after, 4).Count == 0, "healthy attach has no violations");

        var consoleMoved = Snapshot(console: 4, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Active));
        var violations = SessionAttachmentVerifier.Compare(before, consoleMoved, 4);
        Check(violations.Contains("console-session-changed"), "console takeover detected");

        var disturbed = Snapshot(console: 1, (1, Other, WtsConnectState.Disconnected), (4, Owner, WtsConnectState.Active));
        Check(SessionAttachmentVerifier.Compare(before, disturbed, 4).Any(item => item.StartsWith("session-state-changed:1", StringComparison.Ordinal)), "other session disturbance detected");

        var notAttached = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Disconnected));
        Check(SessionAttachmentVerifier.Compare(before, notAttached, 4).Contains("target-session-state-4"), "failed attach detected");

        var duplicateAfter = Snapshot(console: 1, (1, Other, WtsConnectState.Active), (4, Owner, WtsConnectState.Active), (7, Owner, WtsConnectState.Active));
        var duplicateViolations = SessionAttachmentVerifier.Compare(before, duplicateAfter, 4);
        Check(duplicateViolations.Contains("duplicate-owner-session") && duplicateViolations.Contains("session-created:7"), "second logon session detected");

        // The relay must only build for a loopback literal destination.
        Check(RdpConnectionFile.IsLoopbackTarget("127.0.0.1", 3389), "loopback literal accepted");
        Check(!RdpConnectionFile.IsLoopbackTarget("10.0.0.5", 3389), "remote address rejected");
        Check(!RdpConnectionFile.IsLoopbackTarget("127.0.0.1", 0), "invalid port rejected");
        bool rejectedRemote = false;
        try { RdpConnectionFile.Build(13389, userName: "bad\r\nname"); }
        catch (ArgumentException) { rejectedRemote = true; }
        Check(rejectedRemote, "control characters rejected");
        Console.WriteLine($"PASS {count} session attachment planning and verification checks");
        await Task.CompletedTask;
    }

    private static WindowsSessionInventory Snapshot(uint console, params (uint Session, string Sid, WtsConnectState State)[] sessions) =>
        new(console, sessions.Select(item => new WindowsSessionEntry(item.Session, item.Sid, item.Sid == Owner ? "administrator" : "other",
            item.State, Locked: item.State == WtsConnectState.Disconnected, ProtocolType: item.Session == 1 ? 0 : 2)).ToArray(), RdpSessionAttachmentPolicy.DefaultRdpPort);
}