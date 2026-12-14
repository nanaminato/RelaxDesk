using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Mobile.Media;

public sealed record AndroidVideoPreferences(int FramesPerSecond = 30, int Bitrate = 8_000_000, bool Automatic = false,
    int? MaximumHeight = null, bool AllowResolutionReduction = false)
{
    public AndroidVideoPreferences Validate()
    {
        VideoSettingsProtocol.Validate(new(FramesPerSecond, Bitrate, 1, MaximumHeight));
        return this;
    }

    public VideoSettings RequestedSettings(bool allowScaling, int generation = 1)
    {
        if (!Automatic)
            return new(FramesPerSecond, Bitrate, generation, allowScaling ? MaximumHeight : null);
        var initial = AutomaticVideoQuality.Initial(FramesPerSecond, Bitrate, generation, allowScaling && AllowResolutionReduction);
        return allowScaling && MaximumHeight is int cap
            ? initial with { MaximumHeight = Math.Min(initial.MaximumHeight ?? cap, cap) }
            : initial;
    }
}

// Serializes UI changes, protocol acknowledgements and decoder presentation.
// A desired change waits for presentation + acknowledgement + protocol cooldown.
public sealed class AndroidVideoSettings(VideoSettings initial, AndroidVideoPreferences preferences,
    Action<Packet> send, TimeProvider? clock = null, bool allowScaling = false,
    VideoPolicyLimits initialLimits = VideoPolicyLimits.None, AndroidVideoPreferences? negotiatedPreferences = null, bool relayBootstrap = false)
{
    readonly object sync = new();
    readonly ViewerVideoSettings model = new(initial, clock, initialLimits, allowScaling);
    AndroidVideoPreferences desired = preferences.Validate();
    AutomaticVideoQuality automatic = new();
    VideoQualityRecovery recovery = new();
    public bool LargeFrameProtection { get { lock (sync) return recovery.Active; } }
    bool restore = preferences != negotiatedPreferences;
    RelayVideoBudget? relay = relayBootstrap ? new(clock) : null;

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
            recovery = new();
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

    public bool OnLargeFrameLoss(double seconds)
    {
        lock (sync)
        {
            if (relay is not null || !allowScaling || restore || recovery.OnLargeFrameLoss(model, seconds) is not { } target) return false;
            Request(target);
            return true;
        }
    }

    public void Pump(double seconds = 0)
    {
        lock (sync)
        {
            if (!model.Ready) return;
            if (relay is { StartupPending: true } && !restore)
            {
                var ceiling = model.ApplyKnownHostLimits(new(desired.FramesPerSecond, desired.Bitrate,
                    model.Current.Generation, desired.MaximumHeight));
                if (relay.RestoreQuality(model.Current, ceiling) is { } quality) Request(quality);
                return;
            }
            var target = desired.RequestedSettings(allowScaling, model.Current.Generation);
            if (recovery.Active)
            {
                if (recovery.Pump(model, seconds, target) is { } next) Request(next);
                if (!recovery.Active) automatic = new();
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
            if (relay is not null) return;
            if (allowScaling && !restore && recovery.ShouldReduceAfterStall(seconds))
            {
                if (recovery.BackOff(model, seconds) is { } reduced) Request(reduced);
                return;
            }
            if (!desired.Automatic || restore || !model.Ready) return;
            var current = model.Current;
            var target = automatic.ReduceAfterStall(seconds, current, allowScaling && desired.AllowResolutionReduction);
            if (target is not null && model.ApplyKnownHostLimits(target) != current) Request(target);
        }
    }

    public void Observe(ConnectionQualitySample sample)
    {
        lock (sync)
        {
            if (sample.Relay && allowScaling)
            {
                relay ??= new(clock, startup: false);
                if (model.Ready && !restore)
                {
                    var ceiling = model.ApplyKnownHostLimits(new(desired.FramesPerSecond, desired.Bitrate,
                        model.Current.Generation, desired.MaximumHeight));
                    if (relay.Observe(sample, model.Current, ceiling,
                            allowResolutionReduction: desired.Automatic && desired.AllowResolutionReduction) is { } targetRelay)
                        Request(targetRelay);
                }
                return;
            }
            if (relay is not null)
            {
                relay = null;
                recovery = new();
                restore = true;
                Pump(sample.Seconds);
                return;
            }
            recovery.ObservePath(sample.TransportRevision);
            if (recovery.Active)
            {
                if (recovery.Observe(model, sample) is { } next) Request(next);
                return;
            }
            if (!desired.Automatic || restore || !model.Ready) return;
            var current = model.Current;
            var ceilings = model.ApplyKnownHostLimits(new(desired.FramesPerSecond, desired.Bitrate, current.Generation));
            var target = automatic.Observe(sample, current, ceilings.FramesPerSecond, ceilings.Bitrate,
                allowScaling && desired.AllowResolutionReduction);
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
