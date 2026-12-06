using RelaxDesk.Core;

namespace RelaxDesk.Mobile.Media;

public sealed record AndroidVideoPreferences(int FramesPerSecond = 30, int Bitrate = 8_000_000, bool Automatic = false,
    int? MaximumHeight = null)
{
    public AndroidVideoPreferences Validate()
    {
        VideoSettingsProtocol.Validate(new(FramesPerSecond, Bitrate, 1, MaximumHeight));
        return this;
    }
}

// Serializes UI changes, protocol acknowledgements and decoder presentation.
// A desired change waits for presentation + acknowledgement + protocol cooldown.
public sealed class AndroidVideoSettings(VideoSettings initial, AndroidVideoPreferences preferences,
    Action<Packet> send, TimeProvider? clock = null, bool allowScaling = false,
    VideoPolicyLimits initialLimits = VideoPolicyLimits.None)
{
    readonly object sync = new();
    readonly ViewerVideoSettings model = new(initial, clock, initialLimits);
    AndroidVideoPreferences desired = preferences.Validate();
    AutomaticVideoQuality automatic = new();
    bool restore = true;

    public VideoSettings Current { get { lock (sync) return model.Current; } }
    public string? LimitDescription { get { lock (sync) return VideoPolicy.DescribeLimits(model.Current, model.Limits); } }
    public string? RuntimeFallbackDescription => model.PresentedRuntimeFallback switch
    {
        EncoderFallbackReason.HardwareFailed => RelaxDesk.Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"),
        EncoderFallbackReason.HighChromaFailed => RelaxDesk.Core.Localization.Strings.Get("Viewer.Picture444RuntimeFallback"),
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
            var target = desired.Automatic
                ? AutomaticVideoQuality.Initial(desired.FramesPerSecond, desired.Bitrate, model.Current.Generation, allowScaling)
                : new VideoSettings(desired.FramesPerSecond, desired.Bitrate, model.Current.Generation,
                    allowScaling ? desired.MaximumHeight : null);
            Request(target);
            restore = false;
        }
    }
    public void Observe(ConnectionQualitySample sample)
    {
        lock (sync)
        {
            if (!desired.Automatic || restore || !model.Ready) return;
            var target = automatic.Observe(sample, model.Current, desired.FramesPerSecond, desired.Bitrate, allowScaling);
            if (target is not null) Request(target);
        }
    }
    void Request(VideoSettings target)
    {
        if (target == model.Current) return;
        send(new Packet(VideoSettingsProtocol.RequestKind, VideoVersion: VideoSettingsProtocol.Version,
            VideoSettings: model.Request(target.FramesPerSecond, target.Bitrate, target.MaximumHeight)));
    }
}
