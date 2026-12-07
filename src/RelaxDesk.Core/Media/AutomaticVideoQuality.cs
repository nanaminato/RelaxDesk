namespace RelaxDesk.Core;

public sealed record ConnectionQualitySample(double Seconds, double RttMilliseconds, long Frames, long MediaBytes,
    long ViewerDrops, int TransportRevision, VideoQueueStatistics? HostQueue = null, QuicSendStatistics? HostSend = null,
    int CpuLimitedHeight = 0, bool UsesDatagramVideo = false);

public enum AutomaticQualityPreference { Smoothness, Bandwidth }

// Uses existing authenticated heartbeat/media counters, never a synthetic bandwidth probe.
public sealed class AutomaticVideoQuality(AutomaticQualityPreference preference = AutomaticQualityPreference.Smoothness)
{
    const double HostBackpressureWindowFraction = 0.20;
    const int RecoveryWindowsRequired = 3;

    ConnectionQualitySample? previous;
    VideoSettings? recoveryLimit;
    double minimumRtt = double.MaxValue, lastChange = double.NegativeInfinity;
    int badWindows, healthyWindows, cpuLimitedWindows, recoveryWindows;
    bool recoveryProbe;
    double lossFloor, quietRtt, quietLoss;
    int quietWindows;

    public static VideoSettings Initial(int fpsCeiling, int bitrateCeiling, int generation, bool allowScaling = false,
        AutomaticQualityPreference preference = AutomaticQualityPreference.Smoothness)
    {
        int bitrate = Math.Min(preference == AutomaticQualityPreference.Bandwidth ? 4_000_000 : 8_000_000, bitrateCeiling);
        return VideoSettingsProtocol.Validate(new(Math.Min(30, fpsCeiling), bitrate, generation,
            allowScaling ? HeightForBitrate(bitrate) : null));
    }

    public VideoSettings? Observe(ConnectionQualitySample sample, VideoSettings current, int fpsCeiling, int bitrateCeiling,
        bool allowScaling = false)
    {
        VideoSettingsProtocol.Validate(current);
        VideoSettingsProtocol.Validate(new(fpsCeiling, bitrateCeiling, current.Generation));
        if (!double.IsFinite(sample.Seconds) || !double.IsFinite(sample.RttMilliseconds) || sample.Seconds < 0 ||
            sample.TransportRevision < 0 || sample.RttMilliseconds < 0 || sample.Frames < 0 || sample.MediaBytes < 0 || sample.ViewerDrops < 0 ||
            sample.HostQueue is { IsValid: false } || sample.HostSend is { IsValid: false } || sample.CpuLimitedHeight < 0) return null;
        var before = previous;
        if (before is null || sample.TransportRevision != before.TransportRevision ||
            sample.UsesDatagramVideo != before.UsesDatagramVideo || sample.Seconds < before.Seconds ||
            sample.Frames < before.Frames || sample.MediaBytes < before.MediaBytes || sample.ViewerDrops < before.ViewerDrops ||
            sample.HostQueue is { } queue && before.HostQueue is { } oldQueue &&
                (queue.Dropped < oldQueue.Dropped || queue.BackpressureMilliseconds < oldQueue.BackpressureMilliseconds) ||
            sample.HostSend is { } send && before.HostSend is { } oldSend &&
                (send.SentPackets < oldSend.SentPackets || send.EstimatedLostPackets < oldSend.EstimatedLostPackets))
        {
            if (before is not null && (sample.TransportRevision != before.TransportRevision ||
                sample.UsesDatagramVideo != before.UsesDatagramVideo))
                recoveryProbe = false;
            previous = sample;
            minimumRtt = sample.RttMilliseconds;
            badWindows = healthyWindows = quietWindows = cpuLimitedWindows = recoveryWindows = 0;
            lossFloor = 0;
            return null;
        }
        double seconds = sample.Seconds - before.Seconds;
        if (seconds < 4) return null;
        previous = sample;
        minimumRtt = Math.Min(minimumRtt, sample.RttMilliseconds);
        // A long suspend or an idle desktop supplies no useful capacity evidence.
        long frames = sample.Frames - before.Frames;
        if (seconds > 15 || frames == 0 || sample.MediaBytes == before.MediaBytes)
        { badWindows = healthyWindows = quietWindows = cpuLimitedWindows = recoveryWindows = 0; return null; }
        double loss = 0;
        bool lossMeasured = false;
        if (sample.HostSend is { } sent && before.HostSend is { } old && sent.SentPackets - old.SentPackets >= 16)
        {
            loss = (double)(sent.EstimatedLostPackets - old.EstimatedLostPackets) / (sent.SentPackets - old.SentPackets);
            lossMeasured = true;
            lossFloor = Math.Min(lossFloor, loss);
        }
        // On datagram paths the Host already adjusts the encoder using QUIC feedback.
        bool hostBackpressure = !sample.UsesDatagramVideo && sample.HostQueue is { } hostWait && before.HostQueue is { } priorWait &&
            hostWait.BackpressureMilliseconds - priorWait.BackpressureMilliseconds >= seconds * 1000 * HostBackpressureWindowFraction;
        bool hostDrops = sample.HostQueue is { } host && before.HostQueue is { } prior &&
            host.Depth > 0 && host.Dropped - prior.Dropped > Math.Max(1, frames / 10);
        bool viewerPressure = sample.ViewerDrops - before.ViewerDrops > Math.Max(1, frames / 10);
        // Relearn a stable path only after consecutive windows with an empty
        // Host queue and no new drops at either endpoint.
        if (!hostBackpressure && sample.HostQueue is { Depth: 0 } empty && before.HostQueue?.Dropped == empty.Dropped &&
            sample.ViewerDrops == before.ViewerDrops && sample.RttMilliseconds < 1000 && loss < .08)
        {
            if (quietWindows == 0 || Math.Abs(sample.RttMilliseconds - quietRtt) > 8 || Math.Abs(loss - quietLoss) > .01)
            {
                quietRtt = sample.RttMilliseconds;
                quietLoss = loss;
                quietWindows = 0;
            }
            quietWindows = Math.Min(4, quietWindows + 1);
            if (quietWindows == 4)
            {
                minimumRtt = Math.Max(minimumRtt, Math.Min(quietRtt, sample.RttMilliseconds));
                if (lossMeasured && loss >= .04 && quietLoss >= .04)
                    lossFloor = Math.Min(quietLoss, loss);
            }
        }
        else quietWindows = 0;
        bool delayed = sample.RttMilliseconds >= 1000 ||
            sample.RttMilliseconds > minimumRtt * 1.8 && sample.RttMilliseconds - minimumRtt > 40;
        bool congestedLoss = loss >= .05 && loss - lossFloor >= .02;
        bool bad = delayed || congestedLoss || hostBackpressure || hostDrops || viewerPressure;
        bool cpuLimited = allowScaling && sample.CpuLimitedHeight > 0;
        cpuLimitedWindows = cpuLimited ? Math.Min(2, cpuLimitedWindows + 1) : 0;
        badWindows = bad ? badWindows + 1 : 0;
        bool healthy = !bad && !cpuLimited && loss <= .01 && sample.RttMilliseconds <= minimumRtt + 30;
        healthyWindows = healthy ? healthyWindows + 1 : 0;
        if (bad && recoveryProbe) recoveryLimit = null;

        int fps = current.FramesPerSecond, bitrate = current.Bitrate;
        int recoveryFps = Math.Min(fpsCeiling, recoveryLimit?.FramesPerSecond ?? fps);
        int recoveryBitrate = Math.Min(bitrateCeiling, recoveryLimit?.Bitrate ?? bitrate);
        if (recoveryLimit is not null)
        {
            // Require enough moving video to exercise delivery at the current target.
            bool receiving = frames >= fps * seconds / 2 && sample.MediaBytes - before.MediaBytes >= bitrate * seconds / 32;
            bool clearQueue = sample.HostQueue is { Depth: 0 } clear && before.HostQueue is { } previousQueue &&
                clear.Dropped == previousQueue.Dropped &&
                clear.BackpressureMilliseconds - previousQueue.BackpressureMilliseconds <= seconds * 10;
            bool stableDatagrams = !sample.UsesDatagramVideo ||
                (lossMeasured && loss <= .002 && sample.HostSend?.RttMicroseconds is uint senderRtt &&
                 before.HostSend?.RttMicroseconds is uint previousRtt && senderRtt <= previousRtt + Math.Max(8_000, previousRtt * .25));
            recoveryWindows = healthy && receiving && clearQueue && stableDatagrams && sample.ViewerDrops == before.ViewerDrops
                ? recoveryWindows + 1 : 0;
            if (recoveryWindows >= RecoveryWindowsRequired && fps >= recoveryFps && bitrate >= recoveryBitrate)
            {
                recoveryLimit = null;
                recoveryProbe = false;
            }
        }
        if (sample.Seconds - lastChange < 10) return null;
        bool saveBandwidth = preference == AutomaticQualityPreference.Bandwidth;
        bool reducingForCongestion = badWindows >= 2;
        if (reducingForCongestion)
        {
            if (!recoveryProbe) recoveryLimit ??= current;
            fps = Math.Max(5, fps * 3 / 4);
            bitrate = Math.Max(VideoSettingsProtocol.MinimumBitrate, saveBandwidth ? bitrate / 2 : bitrate * 3 / 4);
        }
        else if (cpuLimitedWindows >= 2 && sample.CpuLimitedHeight > 720)
        {
            int height = sample.CpuLimitedHeight switch { <= 1080 => 720, <= 1440 => 1080, <= 2160 => 1440, _ => 2160 };
            if (current.MaximumHeight is int currentHeight && height >= currentHeight) return null;
            cpuLimitedWindows = 0;
            lastChange = sample.Seconds;
            return current with { MaximumHeight = height };
        }
        else if (recoveryLimit is not null && recoveryWindows >= RecoveryWindowsRequired)
        {
            fps = Math.Max(fps, Math.Min(recoveryFps, fps + Math.Max(5, fps / 4)));
            bitrate = Math.Max(bitrate, Math.Min(recoveryBitrate, bitrate + Math.Max(250_000, bitrate / 2)));
            recoveryProbe = true;
        }
        else if (healthyWindows >= (saveBandwidth ? 8 : 6))
        {
            fps = Math.Min(fpsCeiling, fps + Math.Max(5, fps / 4));
            bitrate = Math.Min(bitrateCeiling, bitrate + Math.Max(250_000, bitrate / (saveBandwidth ? 8 : 4)));
            recoveryLimit = null;
            recoveryProbe = false;
        }
        else return null;
        fps = Math.Min(fps, fpsCeiling); bitrate = Math.Min(bitrate, bitrateCeiling);
        badWindows = healthyWindows = recoveryWindows = 0;
        int? heightTarget = allowScaling ? HeightForBitrate(bitrate) : null;
        if (allowScaling && (reducingForCongestion || cpuLimited) && current.MaximumHeight is int limit)
            heightTarget = Math.Min(heightTarget ?? limit, limit);
        var target = new VideoSettings(fps, bitrate, current.Generation, heightTarget);
        if (target == current) return null;
        lastChange = sample.Seconds;
        return target;
    }

    static int? HeightForBitrate(int bitrate) => bitrate switch
    {
        < 5_000_000 => 720,
        < 12_000_000 => 1080,
        < 20_000_000 => 1440,
        < 35_000_000 => 2160,
        _ => null
    };
}
