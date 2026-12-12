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
        lock (sync) { desired = value; automatic = new(); restore = true; Pump(); }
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

    public void Pump()
    {
        lock (sync)
        {
            if (!restore || !model.Ready) return;
            var target = desired.RequestedSettings(allowScaling, model.Current.Generation);
            Request(target);
            restore = false;
        }
    }
    public void ReduceAfterStall(double seconds)
    {
        lock (sync)
        {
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
