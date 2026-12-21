using System.Text.Json;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Tests.Media;

internal static class AutomaticQualityNetworkChecks
{
    private const int WindowSeconds = 5, ImpairAt = 15, RecoverAt = 155, StopAt = 335, Ceiling = 8_000_000;

    private sealed record Profile(string Name, int BitsPerSecond, int ExtraLatencyMs, double PacketLoss);

    private sealed record Change(int Second, string Phase, int Fps, int Bitrate, int? Height);

    public static int Run(bool report = false)
    {
        int checks = 0;
        void Check(bool passed)
        {
            if (!passed) throw new InvalidOperationException($"Adaptive network model check {checks + 1} failed");
            checks++;
        }

        var lan = new Profile("LAN", 100_000_000, 0, 0);
        var profiles = new[]
        {
            new Profile("A", 4_000_000, 30, .005),
            new Profile("B", 2_000_000, 60, .02),
            new Profile("C", 800_000, 100, .05)
        };
        foreach (var preference in Enum.GetValues<AutomaticQualityPreference>())
        foreach (var profile in profiles)
        {
            var policy = new AutomaticVideoQuality(preference);
            var current = AutomaticVideoQuality.Initial(30, Ceiling, 1, allowScaling: true, preference: preference);
            var initial = current;
            var changes = new List<Change>();
            long frames = 0, bytes = 0, dropped = 0;
            ulong packets = 0, lost = 0;
            int lastChange = -10;
            double overCapacitySeconds = 0;

            for (int second = 0; second <= StopAt; second += WindowSeconds)
            {
                // A sample at the boundary describes the window that just ended.
                var active = second > ImpairAt && second <= RecoverAt ? profile : lan;
                bool impaired = active == profile;
                int usedBits = Math.Min(current.Bitrate, active.BitsPerSecond);
                double excess = 1 - (double)usedBits / current.Bitrate;
                if (second != 0)
                {
                    int offeredFrames = current.FramesPerSecond * WindowSeconds;
                    int droppedFrames = (int)Math.Floor(offeredFrames * excess);
                    frames += offeredFrames - droppedFrames;
                    dropped += droppedFrames;
                    bytes += usedBits * WindowSeconds / 8;
                    ulong packetCount = (ulong)(usedBits * WindowSeconds / (8 * 1200));
                    packets += packetCount;
                    lost += (ulong)Math.Ceiling(packetCount * active.PacketLoss);
                    if (impaired && excess > 0) overCapacitySeconds += WindowSeconds;
                }
                double rtt = 20 + active.ExtraLatencyMs + (excess > 0 ? Math.Min(180, 160 * excess) : 0);
                var sample = new ConnectionQualitySample(second, rtt, frames, bytes, 0, 0,
                    new(excess > 0 ? 2 : 0, dropped, 0), new(packets, lost, RttMicroseconds: (uint)(rtt * 1000)),
                    UsesDatagramVideo: true);
                if (policy.Observe(sample, current, 30, Ceiling, allowScaling: true) is not { } next) continue;
                Check(second - lastChange >= 10);
                Check(next.Bitrate is >= VideoSettingsProtocol.MinimumBitrate and <= Ceiling &&
                      next.FramesPerSecond is >= 5 and <= 30 && next.Generation == current.Generation);
                changes.Add(new(second, impaired ? profile.Name : "LAN", next.FramesPerSecond, next.Bitrate, next.MaximumHeight));
                lastChange = second;
                current = next;
            }
            var underLoad = changes.Where(change => change.Phase == profile.Name).ToArray();
            var recovery = changes.Where(change => change.Second > RecoverAt).ToArray();
            if (report) Console.WriteLine(JsonSerializer.Serialize(new
            {
                profile = profile.Name, preference = preference.ToString(), capacityBps = profile.BitsPerSecond,
                extraLatencyMs = profile.ExtraLatencyMs, lossPercent = 100 * profile.PacketLoss,
                lossStartsAt = ImpairAt, recoveryStartsAt = RecoverAt, stopAt = StopAt, overCapacitySeconds, initial, changes,
                final = current
            }));
            if (initial.Bitrate > profile.BitsPerSecond)
                Check(underLoad.Length > 0 && underLoad[0].Bitrate < initial.Bitrate && underLoad.Any(change => change.Bitrate <= profile.BitsPerSecond));
            Check(recovery.Length > 0 && recovery.Zip(recovery.Skip(1)).All(pair =>
                pair.First.Bitrate <= pair.Second.Bitrate && pair.First.Fps <= pair.Second.Fps &&
                (pair.First.Bitrate < pair.Second.Bitrate || pair.First.Fps < pair.Second.Fps)));
            if (profile.Name is "B" or "C")
            {
                Check(underLoad[^1].Bitrate >= profile.BitsPerSecond / 4);
                Check(underLoad[^1].Second <= RecoverAt - 30);
                Check(recovery[0].Second <= RecoverAt + 3 * WindowSeconds);
                Check(current.Bitrate >= (profile.Name == "B" ? 2_000_000 : 1_250_000));
            }
        }
        foreach (string stimulus in new[] { "quiet", "spike", "backpressure", "inflation", "migration", "drops", "queue", "unknown" })
        {
            var policy = new AutomaticVideoQuality();
            var current = new VideoSettings(30, 4_000_000, 1, 1080);
            VideoSettings? action = null;
            int second = 0;
            for (; second <= 6; second++)
            {
                int pressure = stimulus == "backpressure" ? second * 200 : 0;
                int drops = stimulus == "drops" ? second : 0;
                double rtt = stimulus switch
                {
                    "inflation" when second > 0 => 250,
                    "spike" when second == 2 => 310,
                    "migration" when second >= 2 => 300,
                    _ => 180
                };
                var sample = new ConnectionQualitySample(second, rtt, second * 3, second * 30000, 0,
                    stimulus == "migration" && second >= 2 ? 1 : 0,
                    stimulus == "unknown" ? null : new(stimulus == "queue" ? 1 : 0, drops, pressure), UsesDatagramVideo: true);
                action = policy.ObserveNarrowLink(sample, current, allowScaling: true);
                if (action is not null) break;
            }
            int? changedAt = action is null ? null : second;
            if (report) Console.WriteLine(JsonSerializer.Serialize(new { stimulus, changedAt, current, action }));
            if (stimulus is "backpressure" or "inflation" or "drops" or "queue")
                Check(changedAt == 2 && action == new VideoSettings(5, 156000, 1, 720));
            else Check(action is null);
        }
        Console.WriteLine($"PASS {checks} adaptive network-model checks across A/B/C and both preferences");
        return checks;
    }
}
