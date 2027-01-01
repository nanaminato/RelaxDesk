using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests;

internal static class NetworkDiagnosticChecks
{
    public static int Run()
    {
        int count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException($"Network diagnostic check {count + 1} failed: {message}");
            count++;
        }

        static string Loss(QuicSendStatistics? sample) => PacketLossDisplay.Format(sample, key => key);
        string pending = $"Network.PacketLoss {0:F2}% (Network.NoSample)";
        Check(Loss(null) == pending && Loss(new(0, 0)) == pending && Loss(new(1, 2)) == pending,
            "Always show a percentage and identify missing samples");
        Check(Loss(new(50, 0)) == $"Network.PacketLoss {0:F2}%", "Measured zero loss");
        Check(Loss(new(400, 5)) == $"Network.PacketLoss {1.25:F2}%", "Cumulative packet loss percentage");
        Check(QuicSendStatistics.FromCounters(400, 7, 2).EstimatedLossPercent() == 1.25, "Exclude spurious loss");
        Check(new QuicSendStatistics(ulong.MaxValue, ulong.MaxValue).EstimatedLossPercent() == 100, "Large packet counters");

        var recorder = new NetworkDiagnosticRecorder();
        recorder.RecordConnectionStep("route ms=0 start reconnect=False preference=Automatic network=Auto family=PreferIPv6");
        recorder.RecordConnectionStep("route ms=2 candidates cached=True configured=2");
        recorder.RecordConnectionStep("route ms=3 probe source=known state=started");
        recorder.RecordConnectionStep("route ms=100 query state=started");
        recorder.RecordConnectionStep("route ms=145 query state=finished count=2");
        recorder.RecordConnectionStep("route ms=146 probe source=discovered state=started");
        recorder.RecordConnectionStep("route ms=180 selected control_path=DirectTcp reason=direct_won video_path=unknown");
        recorder.RecordConnectionStep("route ms=210 recovery_approval direct=True ice=False relay=True control=True");
        recorder.RecordConnectionStep("route ms=250 recovery_offer_received path=direct attempt=1");
        recorder.RecordConnectionStep("route ms=320 confirmed video_path=DirectQuic control_path=DirectTcp revision=2");
        recorder.RecordIceDiagnostic("video_path state=confirmed transport=UDP family=v6 first_frame_ms=70");

        var current = new SessionPaths(SessionPath.DirectQuic, SessionPath.DirectTcp);
        var snap = recorder.Snapshot(current, current, fallbackReason: null);

        Check(snap.PathPreference == ConnectionPathPreference.Automatic, "PathPreference parsed");
        Check(snap.RequestedNetwork == NetworkMode.Auto, "RequestedNetwork parsed");
        Check(snap.AddressPreference == AddressFamilyPreference.PreferIPv6, "AddressPreference parsed");
        Check(!snap.Reconnect, "Reconnect parsed");
        Check(snap.ProbeCount == 2, "ProbeCount counted started probes");
        Check(snap.QueryCount == 1, "QueryCount counted started queries");
        Check(snap.ControlSelectionReason == "direct_won", "ControlSelectionReason parsed");
        Check(snap.DirectRecoveryApproved && !snap.IceRecoveryApproved && snap.RelayRecoveryApproved && snap.ControlRecoveryApproved,
            "Recovery approval flags parsed");
        Check(snap.RecoveryAttempts == 1, "RecoveryAttempts counted");
        Check(snap.IceEventCount == 1, "IceEventCount counted");
        Check(snap.Events.Count == 11, "All 11 events recorded");

        string timeline = snap.FormatTimeline();
        Check(timeline.Contains("+  100 ms  [Query] query state=started", StringComparison.Ordinal), "Timeline includes query event");
        Check(timeline.Contains("+  320 ms  [Path] confirmed", StringComparison.Ordinal), "Timeline includes confirmed event");

        Check(snap.EvaluateTone(12.5, null) == NetworkHealthTone.Optimal, "DirectQuic low RTT is Optimal");
        Check(snap.EvaluateTone(180.0, null) == NetworkHealthTone.Degraded, "High RTT is Degraded");

        var tcpOnly = recorder.Snapshot(
            new SessionPaths(SessionPath.DirectTcp, SessionPath.DirectTcp),
            new SessionPaths(SessionPath.DirectTcp, SessionPath.DirectTcp),
            fallbackReason: null);
        Check(tcpOnly.EvaluateTone(18.0, null) == NetworkHealthTone.Good, "DirectTcp healthy is Good");

        var relayFallback = recorder.Snapshot(
            new SessionPaths(SessionPath.Relay, SessionPath.Relay),
            new SessionPaths(SessionPath.Relay, SessionPath.Relay),
            fallbackReason: "udp-interrupted");
        Check(relayFallback.EvaluateTone(25.0, null) == NetworkHealthTone.Degraded, "Relay fallback is Degraded");

        var unconfirmed = recorder.Snapshot(current, confirmedPaths: null, fallbackReason: null);
        Check(unconfirmed.EvaluateTone(10.0, null) == NetworkHealthTone.Unknown, "Unconfirmed path is Unknown");

        var bounded = new NetworkDiagnosticRecorder();
        for (int i = 0; i < NetworkDiagnosticRecorder.MaxEvents + 25; i++)
            bounded.RecordConnectionStep($"route ms={i} probe source=known state=started");
        var boundedSnap = bounded.Snapshot(null, null, null);
        Check(boundedSnap.Events.Count == NetworkDiagnosticRecorder.MaxEvents, "Events ring buffer is bounded");
        Check(boundedSnap.Events[0].ElapsedMs == 25, "Oldest events evicted in FIFO order");

        Console.WriteLine($"PASS {count} network diagnostic checks");
        return count;
    }
}
