using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests;

internal static class NetworkDiagnosticChecks
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    public static int Run()
    {
        int count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException($"Network diagnostic check {count + 1} failed: {message}");
            count++;
        }

        var clock = new Clock();
        var window = new PacketLossWindow(clock);
        void Sample(long seconds, ulong sent, ulong lost, int revision = 1)
        {
            clock.Seconds = seconds;
            window.Observe(revision, new(sent, lost));
        }
        string Display() => PacketLossDisplay.Format(window.Read(1), key => key);
        Sample(0, 10000, 500);
        Check(Display() == $"Network.PacketLoss {0:F2}% (Network.NoSample)", "Need a counter baseline");
        Sample(1, 10100, 500);
        Check(Display() == $"Network.PacketLoss {0:F2}%", "Ignore historical loss");
        Sample(7, 10700, 500);
        Sample(10, 11000, 530);
        Check(window.Read(1) == 10, "3 s spike wins over 10 s average");
        Sample(13, 11300, 530);
        Check(window.Read(1) == 3, "10 s rate wins after short window clears");
        Sample(20, 12000, 530);
        Check(window.Read(1) == 0, "Spike expires after 10 s");
        Sample(21, 12000, 530);
        Sample(22, 12050, 529);
        Check(window.Read(1) == 0, "Spurious loss correction cannot show negative loss");
        Sample(23, 5, 1);
        Check(window.Read(1) is null, "Reset counters");
        Sample(24, 105, 2);
        Sample(25, 205, 3, 2);
        Check(window.Read(1) is null && window.Read(2) is null, "Path change isolates samples");
        Sample(27, 605, 43, 2);
        Sample(29, 1205, 43, 2);
        Check(window.Read(2) == 4, "Packet-weighted 10 s rate beats partial short interval");
        Sample(33, 1605, 83, 2);
        Check(window.Read(2) == 10, "Interpolate a 3 s boundary between heartbeats");
        clock.Seconds = 44;
        Check(window.Read(2) is null, "Stale counters expire");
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
