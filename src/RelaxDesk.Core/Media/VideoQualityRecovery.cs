namespace RelaxDesk.Core.Media;

/// <summary>Temporary loss protection for scalable video. Serialize calls with the settings session.
/// Returned targets still need the normal request, acknowledgement and presentation barrier.</summary>
public sealed class VideoQualityRecovery
{
    int? lastPath;
    public void ObservePath(int revision)
    {
        // One partial frame before a handoff and another on the new path
        // are not two congestion signals from the same sender.
        if (lastPath.HasValue && lastPath != revision)
        {
            lastLargeLoss = double.NegativeInfinity;
            preceding = null;
            goodSamples = cleanWindows = flowingWindows = 0;
        }
        lastPath = revision;
    }

    double lastLargeLoss = double.NegativeInfinity;
    double? protectUntil;
    double highResolutionAfter, lastHighProbe = double.NegativeInfinity;
    int highProbeFailures;
    double middleResolutionAfter, lastMiddleProbe = double.NegativeInfinity;
    int middleProbeFailures;
    int probeStage, goodSamples;
    int cleanWindows, flowingWindows;
    double earliestUpgrade;
    ConnectionQualitySample? preceding;
    double lastHealthy = double.NegativeInfinity;
    long previousFrames;
    bool rollbackPending;
    VideoSettings? beforeBitrateProbe;
    double bitrateProbeUntil;
    public bool Active => protectUntil.HasValue;
    public bool ShouldReduceAfterStall(double seconds) => Active || seconds - lastLargeLoss <= 5;

    // Bound keyframe size only after repeated large assembly losses. Never
    // persist the safety cap or override a change in flight from the UI.
    public VideoSettings? OnLargeFrameLoss(ViewerVideoSettings model, double seconds)
    {
        double gap = seconds - lastLargeLoss;
        // One receive burst may retire several adjacent frames, even across
        // multiple reads. Don't count those as separate congestion episodes.
        if (gap < 0.75) return null;
        lastLargeLoss = seconds;
        // A bitrate-only probe already demonstrated a working resolution.
        // Revert it once, without counting a failed resolution promotion.
        if (beforeBitrateProbe is { } previous && seconds <= bitrateProbeUntil && model.Ready &&
            model.Current is { } current && current.Generation == previous.Generation + 1 &&
            current.MaximumHeight == previous.MaximumHeight && current.Bitrate > previous.Bitrate)
        {
            beforeBitrateProbe = null;
            protectUntil = earliestUpgrade = seconds + 60;
            goodSamples = cleanWindows = flowingWindows = 0;
            preceding = null;
            return current with { Bitrate = previous.Bitrate };
        }
        if (protectUntil.HasValue) return BackOff(model, seconds);
        if (gap > 5 || !model.Ready) return null;
        return BackOff(model, seconds);
    }

    // A failed probe should not wait for a second large keyframe to be lost.
    public VideoSettings? BackOff(ViewerVideoSettings model, double seconds)
    {
        beforeBitrateProbe = null;
        protectUntil = seconds + 35;
        earliestUpgrade = seconds + (highProbeFailures == 0 && middleProbeFailures == 0 ? 10 : 15);
        goodSamples = cleanWindows = flowingWindows = 0;
        preceding = null;
        rollbackPending = !model.Ready;
        if (rollbackPending) return null;
        var current = model.Current;
        bool high = (current.MaximumHeight ?? int.MaxValue) > 1080;
        if (high && seconds - lastHighProbe <= 180)
        {
            // Failure soon after an upgrade: leave 1080p available while
            // suppressing repeated high resolution probes for 2, 4, then 8 min.
            highProbeFailures = Math.Min(3, highProbeFailures + 1);
            highResolutionAfter = seconds + (60 << highProbeFailures);
        }
        else if (high) highProbeFailures = 0;
        // Count a failed 1080p promotion only once. Continued loss at 720p
        // must not multiply the backoff for a probe that never happened.
        if (current.MaximumHeight == 1080 && double.IsFinite(lastMiddleProbe))
        {
            if (seconds - lastMiddleProbe <= 180)
            {
                middleProbeFailures = Math.Min(3, middleProbeFailures + 1);
                middleResolutionAfter = seconds + (60 << middleProbeFailures);
            }
            else middleProbeFailures = 0;
            lastMiddleProbe = double.NegativeInfinity;
        }
        probeStage = high ? 1 : 0;
        var target = current with { MaximumHeight = high ? 1080 : 720,
            Bitrate = Math.Min(current.Bitrate, high ? 5_000_000 : 4_000_000) };
        if (model.ApplyKnownHostLimits(target) == current) return null;
        return target;
    }

    public VideoSettings? Pump(ViewerVideoSettings model, double seconds, VideoSettings target)
    {
        if (!model.Ready) return null;
        if (rollbackPending) return BackOff(model, seconds);
        if (protectUntil is double until)
        {
            bool sustained = seconds >= earliestUpgrade && flowingWindows >= 3;
            bool fast = sustained || seconds >= earliestUpgrade && cleanWindows >= 2;
            if ((!fast && seconds < until) || goodSamples < 2 || seconds - lastHealthy > 8) return null;
            // Keep bitrate bounded across the resolution change. Release the
            // original ceiling only after another healthy observation window.
            if (probeStage == 0 && (target.MaximumHeight ?? int.MaxValue) >= 1080)
            {
                if (seconds < middleResolutionAfter && (!sustained || middleProbeFailures > 1)) return null;
                lastMiddleProbe = seconds;
                probeStage = 1;
                target = target with { MaximumHeight = 1080, Bitrate = Math.Min(target.Bitrate, 5_000_000) };
            }
            else if (seconds < highResolutionAfter && (!sustained || highProbeFailures > 1)) return null;
            else if (probeStage < 2 && (target.MaximumHeight ?? int.MaxValue) > 1080)
            {
                lastMiddleProbe = double.NegativeInfinity;
                middleProbeFailures = 0;
                lastHighProbe = seconds;
                probeStage = 2;
                target = target with { Bitrate = Math.Min(target.Bitrate, 6_000_000) };
            }
            else if (target.Bitrate > model.Current.Bitrate + model.Current.Bitrate / 2 &&
                model.ApplyKnownHostLimits(target).Bitrate > model.Current.Bitrate)
            {
                target = target with { Bitrate = model.Current.Bitrate + model.Current.Bitrate / 2 };
            }
            else
            {
                protectUntil = null;
            }
            if (protectUntil.HasValue) protectUntil = seconds + 20;
            earliestUpgrade = seconds + 10;
            goodSamples = cleanWindows = flowingWindows = 0;
            preceding = null;
            var projected = model.ApplyKnownHostLimits(target);
            var current = model.Current;
            if (projected.MaximumHeight == current.MaximumHeight && projected.Bitrate > current.Bitrate &&
                projected.FramesPerSecond == current.FramesPerSecond)
            {
                beforeBitrateProbe = current;
                bitrateProbeUntil = seconds + 30;
            }
            return projected != current ? target : null;
        }
        return null;
    }

    public VideoSettings? Observe(ViewerVideoSettings model, ConnectionQualitySample sample)
    {
        if (protectUntil.HasValue)
        {
            bool progress = sample.Frames > previousFrames;
            previousFrames = sample.Frames;
            if (!sample.UsesDatagramVideo && sample.TransportRevision > 0 && sample.RttMilliseconds < 250)
            {
                // A temporary TCP handoff is not a failed resolution probe.
                // Require fresh QUIC observations before any further promotion.
                preceding = null;
                goodSamples = cleanWindows = flowingWindows = 0;
                return null;
            }
            if (!sample.UsesDatagramVideo || sample.RttMilliseconds >= 250)
                return BackOff(model, sample.Seconds);
            if (!progress || !model.Ready || sample.RttMilliseconds > 120)
            {
                goodSamples = cleanWindows = flowingWindows = 0;
                preceding = null;
                return null;
            }
            // A quiet screen or lower RTT alone is not a bandwidth probe.
            // Require actual traffic and no new sender loss or decoder drops.
            if (preceding is { HostSend: { } old } prior && sample.HostSend is { } live &&
                sample.Seconds - prior.Seconds is >= 1 and <= 8 &&
                prior.TransportRevision == sample.TransportRevision &&
                sample.RttMilliseconds <= 80 && sample.ViewerDrops == prior.ViewerDrops &&
                sample.MediaBytes > prior.MediaBytes && live.SentPackets > old.SentPackets &&
                live.EstimatedLostPackets == old.EstimatedLostPackets &&
                live.VideoQueueDrops == old.VideoQueueDrops && live.VideoQueueDepth is null or 0)
                cleanWindows++;
            else cleanWindows = 0;
            // Do not let one isolated fragment loss hold 720p for minutes.
            // Require three busy low-delay windows on the same path, and
            // respect the full cooldown after a second failed promotion.
            if (preceding is { HostSend: { } priorSend } prev && sample.HostSend is { } send &&
                sample.TransportRevision == prev.TransportRevision &&
                sample.Seconds - prev.Seconds is >= 1 and <= 8 &&
                sample.Frames - prev.Frames >= 10 * (sample.Seconds - prev.Seconds) &&
                sample.MediaBytes - prev.MediaBytes >= 100000 * (sample.Seconds - prev.Seconds) &&
                sample.RttMilliseconds is > 0 and <= 80 && sample.ViewerDrops == prev.ViewerDrops &&
                send.SentPackets > priorSend.SentPackets && send.EstimatedLostPackets >= priorSend.EstimatedLostPackets &&
                (send.EstimatedLostPackets - priorSend.EstimatedLostPackets) <= (send.SentPackets - priorSend.SentPackets) / 500 &&
                send.VideoQueueDepth is null or 0 && send.VideoQueueDrops == priorSend.VideoQueueDrops &&
                (sample.HostQueue is not { } queue || prev.HostQueue is not { } oldQueue ||
                 queue.BackpressureMilliseconds - oldQueue.BackpressureMilliseconds is >= 0 and <= 100))
                flowingWindows++;
            else flowingWindows = 0;
            preceding = sample;
            if (sample.Seconds - lastHealthy > 8) goodSamples = 0;
            lastHealthy = sample.Seconds;
            goodSamples++;
            return null;
        }
        return null;
    }
}
