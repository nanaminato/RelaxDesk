using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Mobile.Media;

public sealed record AndroidVideoPreferences(int FramesPerSecond = 30, int Bitrate = 8_000_000, bool Automatic = false,
    int? MaximumHeight = null)
{
    public AndroidVideoPreferences Validate()
    {
        VideoSettingsProtocol.Validate(new(FramesPerSecond, Bitrate, 1, MaximumHeight));
        return this;
    }

    public VideoSettings RequestedSettings(bool allowScaling, int generation = 1) =>
        Automatic
            ? AutomaticVideoQuality.Initial(FramesPerSecond, Bitrate, generation, allowScaling)
            : new(FramesPerSecond, Bitrate, generation, allowScaling ? MaximumHeight : null);
}

// Serializes UI changes, protocol acknowledgements and decoder presentation.
// A desired change waits for presentation + acknowledgement + protocol cooldown.
public sealed class AndroidVideoSettings(VideoSettings initial, AndroidVideoPreferences preferences,
    Action<Packet> send, TimeProvider? clock = null, bool allowScaling = false,
    VideoPolicyLimits initialLimits = VideoPolicyLimits.None, AndroidVideoPreferences? negotiatedPreferences = null)
{
    readonly object sync = new();
    readonly ViewerVideoSettings model = new(initial, clock, initialLimits, allowScaling);
    AndroidVideoPreferences desired = preferences.Validate();
    AutomaticVideoQuality automatic = new();
    double lastLargeLoss = double.NegativeInfinity;
    double? protectUntil;
    double highResolutionAfter, lastHighProbe = double.NegativeInfinity;
    int highProbeFailures;
    double middleResolutionAfter, lastMiddleProbe = double.NegativeInfinity;
    int middleProbeFailures;
    int probeStage, goodSamples;
    int cleanWindows;
    double earliestUpgrade;
    ConnectionQualitySample? preceding;
    double lastHealthy = double.NegativeInfinity;
    long previousFrames;
    bool rollbackPending;
    public bool LargeFrameProtection { get { lock (sync) return protectUntil.HasValue; } }
    bool restore = preferences != negotiatedPreferences;

    public VideoSettings Current { get { lock (sync) return model.Current; } }
    public string? LimitDescription { get { lock (sync) return VideoPolicy.DescribeLimits(model.Current, model.Limits); } }
    public string? RuntimeFallbackDescription => model.PresentedRuntimeFallback switch
    {
        EncoderFallbackReason.HardwareFailed => RelaxDesk.Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"),
        EncoderFallbackReason.HighChromaFailed => RelaxDesk.Core.Localization.Strings.Get("Viewer.Picture444RuntimeFallback"),
        EncoderFallbackReason.QualityBudgetExceeded => RelaxDesk.Core.Localization.Strings.Get("Viewer.QualityBudgetExceeded"),
        _ => null
    };
    public bool Pending { get { lock (sync) return restore || model.Pending; } }
    public void Configure(AndroidVideoPreferences value)
    {
        value.Validate();
        lock (sync)
        {
            desired = value;
            protectUntil = null;
            rollbackPending = false;
            highResolutionAfter = highProbeFailures = 0;
            lastHighProbe = double.NegativeInfinity;
            middleResolutionAfter = middleProbeFailures = 0;
            lastMiddleProbe = double.NegativeInfinity;
            lastLargeLoss = double.NegativeInfinity;
            automatic = new();
            restore = true;
            Pump();
        }
    }
    public bool Accept(MediaFrame frame) { lock (sync) return model.Accept(frame); }
    public bool Accept(MediaFrame frame, out int? maximumHeight) { lock (sync) return model.Accept(frame, out maximumHeight); }
    public void Presented(MediaFrame frame) { lock (sync) { model.Presented(frame); } }
    public void BindRequestSequence(long sequence)
    {
        lock (sync) model.BindRequestSequence(sequence);
    }

    public bool Receive(Packet packet)
    {
        lock (sync) return model.Receive(packet);
    }

    // Bound keyframe size only after repeated large assembly losses. Never
    // persist the safety cap or override a change in flight from the UI.
    public bool OnLargeFrameLoss(double seconds)
    {
        lock (sync)
        {
            double gap = seconds - lastLargeLoss;
            lastLargeLoss = seconds;
            if (protectUntil.HasValue) return BackOff(seconds);
            if (gap > 5 || !allowScaling || restore || !model.Ready) return false;
            return BackOff(seconds);
        }
    }

    // A failed probe should not wait for a second large keyframe to be lost.
    bool BackOff(double seconds)
    {
        protectUntil = seconds + 60;
        earliestUpgrade = seconds + 20;
        goodSamples = cleanWindows = 0;
        preceding = null;
        rollbackPending = !model.Ready;
        if (rollbackPending) return false;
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
        if (model.ApplyKnownHostLimits(target) == current) return false;
        Request(target);
        return true;
    }

    public void Pump(double seconds = 0)
    {
        lock (sync)
        {
            if (!model.Ready) return;
            if (rollbackPending) { BackOff(seconds); return; }
            var target = desired.RequestedSettings(allowScaling, model.Current.Generation);
            if (protectUntil is double until)
            {
                bool fast = seconds >= earliestUpgrade && cleanWindows >= 3;
                if ((!fast && seconds < until) || goodSamples < 2 || seconds - lastHealthy > 8) return;
                // Keep bitrate bounded across the resolution change. Release the
                // original ceiling only after another healthy observation window.
                if (probeStage == 0 && (target.MaximumHeight ?? int.MaxValue) >= 1080)
                {
                    if (seconds < middleResolutionAfter) return;
                    lastMiddleProbe = seconds;
                    probeStage = 1;
                    target = target with { MaximumHeight = 1080, Bitrate = Math.Min(target.Bitrate, 5_000_000) };
                }
                else if (seconds < highResolutionAfter) return;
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
                    automatic = new();
                }
                if (protectUntil.HasValue) protectUntil = seconds + 30;
                earliestUpgrade = seconds + 15;
                goodSamples = cleanWindows = 0;
                preceding = null;
                if (model.ApplyKnownHostLimits(target) != model.Current) Request(target);
                return;
            }
            if (!restore) return;
            Request(target);
            restore = false;
        }
    }
    public void ReduceAfterStall(double seconds)
    {
        lock (sync)
        {
            if (protectUntil.HasValue || allowScaling && !restore && seconds - lastLargeLoss <= 5)
            {
                BackOff(seconds);
                return;
            }
            if (!desired.Automatic || restore || !model.Ready) return;
            var current = model.Current;
            var target = automatic.ReduceAfterStall(seconds, current, allowScaling);
            if (target is not null && model.ApplyKnownHostLimits(target) != current) Request(target);
        }
    }

    public void Observe(ConnectionQualitySample sample)
    {
        lock (sync)
        {
            if (protectUntil.HasValue)
            {
                bool progress = sample.Frames > previousFrames;
                previousFrames = sample.Frames;
                if (!sample.UsesDatagramVideo || sample.RttMilliseconds >= 250)
                {
                    BackOff(sample.Seconds);
                    return;
                }
                if (!progress || !model.Ready || sample.RttMilliseconds > 120)
                {
                    goodSamples = cleanWindows = 0;
                    preceding = null;
                    return;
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
                preceding = sample;
                if (sample.Seconds - lastHealthy > 8) goodSamples = 0;
                lastHealthy = sample.Seconds;
                goodSamples++;
                return;
            }
            if (!desired.Automatic || restore || !model.Ready) return;
            var current = model.Current;
            var ceilings = model.ApplyKnownHostLimits(new(desired.FramesPerSecond, desired.Bitrate, current.Generation));
            var target = automatic.Observe(sample, current, ceilings.FramesPerSecond, ceilings.Bitrate, allowScaling);
            if (target is not null && model.ApplyKnownHostLimits(target) != current) Request(target);
        }
    }
    void Request(VideoSettings target)
    {
        if (target == model.Current) return;
        send(new Packet(VideoSettingsProtocol.RequestKind, VideoVersion: VideoSettingsProtocol.Version,
            VideoSettings: model.Request(target.FramesPerSecond, target.Bitrate, target.MaximumHeight)));
    }
}
