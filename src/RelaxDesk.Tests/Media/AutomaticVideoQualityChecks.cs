using RelaxDesk.Core.Media;

namespace RelaxDesk.Tests.Media;

internal static class AutomaticVideoQualityChecks
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool value) { if (!value) throw new Exception($"Automatic video quality check {checks + 1}"); checks++; }
        var current = new VideoSettings(30, 8_000_000, 1);
        Check(AutomaticVideoQuality.Initial(144, 100_000_000, 1) == current);
        Check(AutomaticVideoQuality.Initial(15, 2_000_000, 1) == new VideoSettings(15, 2_000_000, 1));
        ConnectionQualitySample Sample(int index, double rtt = 20, int revision = 0) =>
            new(index * 5, rtt, index * 100, index * 1_000_000, 0, revision);
        var policy = new AutomaticVideoQuality();
        Check(policy.Observe(Sample(0), current, 144, 100_000_000) is null);
        Check(policy.Observe(Sample(1, 150), current, 144, 100_000_000) is null);
        var lower = policy.Observe(Sample(2, 150), current, 144, 100_000_000);
        Check(lower == current with { FramesPerSecond = 22, Bitrate = 6_000_000 });
        Check(policy.Observe(Sample(3, 150), lower!, 144, 100_000_000) is null);
        var next = policy.Observe(Sample(4, 150), lower!, 144, 100_000_000);
        Check(next is { FramesPerSecond:16, Bitrate:4_500_000 });
        Check(policy.Observe(Sample(5, 20, 1), next!, 144, 100_000_000) is null); // Fresh path baseline.
        for (int i = 6; i < 11; i++) Check(policy.Observe(Sample(i, 20, 1), next!, 144, 100_000_000) is null);
        Check(policy.Observe(Sample(11, 20, 1), next!, 144, 100_000_000) is { FramesPerSecond:21, Bitrate:5_625_000 });
        policy = new();
        Check(policy.Observe(Sample(0, 350), current, 30, 8_000_000) is null);
        for (int i = 1; i <= 12; i++) Check(policy.Observe(Sample(i, 350), current, 30, 8_000_000) is null); // Stable long-distance RTT.
        policy = new();
        Check(policy.Observe(Sample(0), current, 144, 100_000_000) is null);
        for (int i = 1; i <= 10; i++)
            Check(policy.Observe(Sample(i) with { Frames = 0, MediaBytes = 0 }, current, 144, 100_000_000) is null);
        foreach (string reason in new[] { "loss", "viewer", "host" })
        {
            policy = new();
            ConnectionQualitySample Pressure(int i) => Sample(i) with
            {
                ViewerDrops = reason == "viewer" ? i * 20 : 0,
                HostQueue = reason == "host" ? new(1, i * 20, 0) : null,
                HostSend = reason == "loss" ? new((ulong)(i * 100), (ulong)(i * 10)) : null
            };
            Check(policy.Observe(Pressure(0), current, 60, 20_000_000) is null);
            Check(policy.Observe(Pressure(1), current, 60, 20_000_000) is null);
            Check(policy.Observe(Pressure(2), current, 60, 20_000_000) is { FramesPerSecond:22, Bitrate:6_000_000 });
        }
        policy = new();
        Check(policy.Observe(Sample(0), current, 31, 8_500_000) is null);
        for (int i = 1; i < 6; i++) Check(policy.Observe(Sample(i), current, 31, 8_500_000) is null);
        Check(policy.Observe(Sample(6), current, 31, 8_500_000) is { FramesPerSecond:31, Bitrate:8_500_000 });
        Check(policy.Observe(Sample(7) with { RttMilliseconds = double.NaN }, current, 31, 8_500_000) is null);
        Check(policy.Observe(Sample(7) with { HostSend = new(1, 2) }, current, 31, 8_500_000) is null);
        Check(policy.Observe(Sample(0), current, 31, 8_500_000) is null); // Reset counters.
        Check(policy.Observe(Sample(1) with { Seconds = 1 }, current, 31, 8_500_000) is null);
        Check(policy.Observe(Sample(10), current, 31, 8_500_000) is null); // Suspend.
        var scaled = AutomaticVideoQuality.Initial(60, 16_000_000, 1, allowScaling: true);
        Check(scaled.MaximumHeight == 1080);
        var cpuPolicy = new AutomaticVideoQuality();
        ConnectionQualitySample CpuSample(int i, int height = 1080) => Sample(i) with { CpuLimitedHeight = height };
        Check(cpuPolicy.Observe(CpuSample(0), scaled, 60, 16_000_000, allowScaling: true) is null);
        Check(cpuPolicy.Observe(CpuSample(1), scaled, 60, 16_000_000, allowScaling: true) is null);
        Check(cpuPolicy.Observe(CpuSample(2), scaled, 60, 16_000_000, allowScaling: true) ==
              scaled with { MaximumHeight = 720 });
        for (int i = 3; i <= 10; i++)
            Check(cpuPolicy.Observe(CpuSample(i, 720), scaled with { MaximumHeight = 720 }, 60, 16_000_000, allowScaling: true) is null);
        var cpuReduced = scaled with { MaximumHeight = 720 };
        Check(cpuPolicy.Observe(Sample(11, 150), cpuReduced, 60, 16_000_000, allowScaling: true) is null);
        Check(cpuPolicy.Observe(Sample(12, 150), cpuReduced, 60, 16_000_000, allowScaling: true) is
            { FramesPerSecond: 22, Bitrate: 6_000_000, MaximumHeight: 720 });
        cpuPolicy = new();
        for (int i = 0; i < 3; i++) Check(cpuPolicy.Observe(CpuSample(i), current, 60, 16_000_000) is null);
        Check(AutomaticVideoQuality.Initial(30, 4_000_000, 1, allowScaling: true).MaximumHeight == 720);
        policy = new();
        _ = policy.Observe(Sample(0), scaled, 60, 16_000_000, allowScaling: true);
        _ = policy.Observe(Sample(1, 150), scaled, 60, 16_000_000, allowScaling: true);
        var scaledLower = policy.Observe(Sample(2, 150), scaled, 60, 16_000_000, allowScaling: true);
        Check(scaledLower is { FramesPerSecond: 22, Bitrate: 6_000_000, MaximumHeight: 1080 });
        _ = policy.Observe(Sample(3, 150), scaledLower!, 60, 16_000_000, allowScaling: true);
        var scaledLowest = policy.Observe(Sample(4, 150), scaledLower!, 60, 16_000_000, allowScaling: true);
        Check(scaledLowest is { FramesPerSecond: 16, Bitrate: 4_500_000, MaximumHeight: 720 });
        for (int i = 5; i < 10; i++)
            Check(policy.Observe(Sample(i), scaledLowest!, 60, 16_000_000, allowScaling: true) is null);
        Check(policy.Observe(Sample(10), scaledLowest!, 60, 16_000_000, allowScaling: true) is
            { FramesPerSecond: 21, Bitrate: 5_625_000, MaximumHeight: 1080 });
        var saver = AutomaticVideoQuality.Initial(60, 16_000_000, 1, preference: AutomaticQualityPreference.Bandwidth);
        Check(saver is { Bitrate: 4_000_000, MaximumHeight: null });
        policy = new(AutomaticQualityPreference.Bandwidth);
        _ = policy.Observe(Sample(0), saver, 60, 16_000_000);
        _ = policy.Observe(Sample(1, 150), saver, 60, 16_000_000);
        var saverLower = policy.Observe(Sample(2, 150), saver, 60, 16_000_000);
        Check(saverLower is { FramesPerSecond: 22, Bitrate: 2_000_000, MaximumHeight: null });
        for (int i = 3; i < 10; i++)
            Check(policy.Observe(Sample(i), saverLower!, 60, 16_000_000) is null);
        Check(policy.Observe(Sample(10), saverLower!, 60, 16_000_000) is
            { Bitrate: 2_250_000, MaximumHeight: null });

        policy = new(AutomaticQualityPreference.Bandwidth);
        ConnectionQualitySample Backpressure(int i, long waitMs) => Sample(i) with { HostQueue = new(0, 0, waitMs) };
        Check(policy.Observe(Backpressure(0, 0), saver, 60, 16_000_000) is null);
        Check(policy.Observe(Backpressure(1, 1_600), saver, 60, 16_000_000) is null);
        var lowerForBackpressure = policy.Observe(Backpressure(2, 3_200), saver, 60, 16_000_000);
        Check(lowerForBackpressure is { FramesPerSecond: 22, Bitrate: 2_000_000 });
        for (int i = 3; i < 5; i++)
            Check(policy.Observe(Backpressure(i, 3_200), lowerForBackpressure!, 60, 16_000_000) is null);
        var firstProbe = policy.Observe(Backpressure(5, 3_200), lowerForBackpressure!, 60, 16_000_000);
        Check(firstProbe is { FramesPerSecond: 27, Bitrate: 3_000_000 });
        Check(policy.Observe(Backpressure(6, 4_800), firstProbe!, 60, 16_000_000) is null);
        var failedProbe = policy.Observe(Backpressure(7, 6_400), firstProbe!, 60, 16_000_000);
        Check(failedProbe is { FramesPerSecond: 20, Bitrate: 1_500_000 });
        for (int i = 8; i < 15; i++)
            Check(policy.Observe(Backpressure(i, 6_400), failedProbe!, 60, 16_000_000) is null);
        Check(policy.Observe(Backpressure(15, 6_400), failedProbe!, 60, 16_000_000) is
            { FramesPerSecond: 25, Bitrate: 1_750_000 });

        policy = new(AutomaticQualityPreference.Bandwidth);
        _ = policy.Observe(Backpressure(0, 0), saver, 60, 16_000_000);
        _ = policy.Observe(Backpressure(1, 1_600), saver, 60, 16_000_000);
        lowerForBackpressure = policy.Observe(Backpressure(2, 3_200), saver, 60, 16_000_000);
        Check(lowerForBackpressure is { FramesPerSecond: 22, Bitrate: 2_000_000 });
        ConnectionQualitySample RecoveredDatagrams(int i, uint rtt, int dropped = 0) => Backpressure(i, 3_200) with
        {
            TransportRevision = 1, UsesDatagramVideo = true,
            HostSend = new((ulong)i * 400, 0, RttMicroseconds: rtt), ViewerDrops = dropped
        };
        Check(policy.Observe(RecoveredDatagrams(3, 20_000), lowerForBackpressure!, 60, 16_000_000) is null);
        for (int i = 4; i <= 6; i++)
            Check(policy.Observe(RecoveredDatagrams(i, 20_000) with { HostSend = null }, lowerForBackpressure!, 60, 16_000_000) is null);
        Check(policy.Observe(RecoveredDatagrams(7, 20_000), lowerForBackpressure!, 60, 16_000_000) is null);
        Check(policy.Observe(RecoveredDatagrams(8, 50_000), lowerForBackpressure!, 60, 16_000_000) is null);
        Check(policy.Observe(RecoveredDatagrams(9, 20_000), lowerForBackpressure!, 60, 16_000_000) is null);
        var sparse = RecoveredDatagrams(10, 20_000) with { MediaBytes = 9_001_000, Frames = 902, ViewerDrops = 1 };
        Check(policy.Observe(sparse, lowerForBackpressure!, 60, 16_000_000) is null);
        // Eight ordinary healthy windows have elapsed. Sparse updates retain the ordinary recovery step.
        var ordinaryRecovery = policy.Observe(RecoveredDatagrams(11, 20_000, 1), lowerForBackpressure!, 60, 16_000_000);
        Check(ordinaryRecovery is { FramesPerSecond: 27, Bitrate: 2_250_000 });

        policy = new(AutomaticQualityPreference.Bandwidth);
        _ = policy.Observe(Backpressure(0, 0), saver, 60, 16_000_000);
        _ = policy.Observe(Backpressure(1, 1_600), saver, 60, 16_000_000);
        lowerForBackpressure = policy.Observe(Backpressure(2, 3_200), saver, 60, 16_000_000);
        _ = policy.Observe(RecoveredDatagrams(3, 20_000), lowerForBackpressure!, 60, 16_000_000);
        for (int i = 4; i < 6; i++)
            Check(policy.Observe(RecoveredDatagrams(i, 20_000), lowerForBackpressure!, 60, 16_000_000) is null);
        firstProbe = policy.Observe(RecoveredDatagrams(6, 20_000), lowerForBackpressure!, 60, 16_000_000);
        Check(firstProbe is { FramesPerSecond: 27, Bitrate: 3_000_000 });
        for (int i = 7; i < 9; i++)
            Check(policy.Observe(RecoveredDatagrams(i, 20_000), firstProbe!, 60, 16_000_000) is null);
        Check(policy.Observe(RecoveredDatagrams(9, 20_000), firstProbe!, 60, 16_000_000) is
            { FramesPerSecond: 30, Bitrate: 4_000_000 });
        policy = new(AutomaticQualityPreference.Bandwidth);
        for (int i = 0; i < 3; i++)
            Check(policy.Observe(Backpressure(i, i * 1_600) with { UsesDatagramVideo = true }, saver, 60, 16_000_000) is null);
        Check(policy.Observe(Backpressure(3, 4_800) with { TransportRevision = 1 }, saver, 60, 16_000_000) is null);
        Check(policy.Observe(Backpressure(4, 6_400) with { TransportRevision = 1 }, saver, 60, 16_000_000) is null);
        Check(policy.Observe(Backpressure(5, 8_000) with { TransportRevision = 1 }, saver, 60, 16_000_000) is
            { FramesPerSecond: 22, Bitrate: 2_000_000 });

        policy = new();
        ulong lost = 0;
        var stable = current;
        ConnectionQualitySample WithPath(int i, double rtt, ulong lossesPerWindow, int queueDepth = 0, long drops = 0)
        {
            lost += lossesPerWindow;
            return Sample(i, rtt) with { HostQueue = new(queueDepth, drops, 0), HostSend = new((ulong)i * 1000, lost) };
        }
        _ = policy.Observe(WithPath(0, 20, 0), stable, 60, 16_000_000);
        for (int i = 1; i <= 4; i++)
            stable = policy.Observe(WithPath(i, 120, 50), stable, 60, 16_000_000) ?? stable;
        Check(stable.Bitrate == 6_000_000); // One protective decrease while the new baseline is unknown.
        for (int i = 5; i <= 10; i++)
            Check(policy.Observe(WithPath(i, 120, 50), stable, 60, 16_000_000) is null);
        Check(policy.Observe(WithPath(11, 120, 80), stable, 60, 16_000_000) is null);
        Check(policy.Observe(WithPath(12, 120, 80), stable, 60, 16_000_000) is { Bitrate: 4_500_000 });
        Check(policy.Observe(WithPath(13, 120, 50, 2, 20), stable, 60, 16_000_000) is null);
        Check(policy.Observe(WithPath(14, 120, 50, 2, 40), stable, 60, 16_000_000) is { Bitrate: 4_500_000 });
        return checks;
    }
}