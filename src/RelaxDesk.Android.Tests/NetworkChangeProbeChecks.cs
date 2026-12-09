using RelaxDesk.Core.Connection;

internal static class NetworkChangeProbeChecks
{
    public static void Run()
    {
        var time = new ManualTime();
        var probe = new NetworkChangeProbe(time);
        Check(probe.Poll() == NetworkProbeAction.None && !probe.ChangePending, "idle");
        probe.Notify();
        time.Advance(400);
        probe.Notify();
        time.Advance(499);
        Check(probe.Poll() == NetworkProbeAction.None, "loss and availability notifications are debounced");
        time.Advance(1);
        Check(probe.Poll() == NetworkProbeAction.Ping, "one probe after the quiet period");
        probe.Acknowledge(70);
        probe.Sent(71);
        probe.Acknowledge(70);
        Check(probe.ChangePending && probe.Poll() == NetworkProbeAction.None, "unrelated heartbeat cannot clear the probe");
        probe.Acknowledge(71);
        Check(!probe.ChangePending, "matching authenticated reply keeps the same session");

        probe.Notify();
        time.Advance(500);
        Check(probe.Poll() == NetworkProbeAction.Ping, "subsequent network change is probed");
        probe.Sent(72);
        probe.Notify();
        probe.Acknowledge(72);
        Check(probe.ChangePending && probe.Poll() == NetworkProbeAction.None, "new route remains pending after old reply");
        time.Advance(500);
        Check(probe.Poll() == NetworkProbeAction.Ping, "new route gets its own probe");
        probe.Sent(73);
        time.Advance(3999);
        Check(probe.Poll() == NetworkProbeAction.None, "no premature reconnect");
        time.Advance(1);
        probe.Acknowledge(73);
        Check(probe.Poll() == NetworkProbeAction.Reconnect && probe.ChangePending, "late reply does not bypass bounded recovery");

        var queued = new NetworkChangeProbe(time);
        queued.Notify();
        time.Advance(500);
        Check(queued.Poll() == NetworkProbeAction.Ping, "queued control probe starts the same budget");
        time.Advance(4000);
        Check(queued.Poll() == NetworkProbeAction.Reconnect, "stalled control writer causes bounded recovery");
        Console.WriteLine("PASS Android route probe debounce, sequence matching, control queue expiry and TCP recovery deadline");
    }

    static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException($"Android route probe failed: {scenario}");
    }

    sealed class ManualTime : TimeProvider
    {
        long milliseconds;
        public void Advance(long elapsed) => milliseconds += elapsed;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => milliseconds;
    }
}
