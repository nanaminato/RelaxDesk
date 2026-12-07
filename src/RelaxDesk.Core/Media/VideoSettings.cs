namespace RelaxDesk.Core;

public sealed record VideoSettings(int FramesPerSecond,int Bitrate,int Generation,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? MaximumHeight = null);
public static class VideoSettingsProtocol
{
    public const int Version = 5;
    public const string RequestKind = "video-settings-v4";
    public const string StateKind = "video-settings-state-v4";
    public const string FallbackKind = "video-settings-fallback-v4";
    public static bool IsState(string kind) => kind is StateKind or FallbackKind;
    public static bool IsRuntimeFallback(EncoderFallbackReason reason) =>
        reason is EncoderFallbackReason.HardwareFailed or EncoderFallbackReason.HighChromaFailed or EncoderFallbackReason.QualityBudgetExceeded;
    public const string PolicyUnavailableKind = "admission-video-policy-unavailable-v1";
    public const int MinimumBitrate=100_000,MaximumBitrate=100_000_000;
    public static readonly VideoSettings Default=new(30,8_000_000,1);
    public static bool Supported(int version)=>version is 0 or Version;
    public static bool ValidInitialRequest(VideoSettings? settings, bool allowScaling) =>
        settings is null || settings.Generation == 1 && (allowScaling || settings.MaximumHeight is null) && Valid(settings);
    public static bool Empty(Packet p)=>p.VideoVersion==0&&p.VideoSettings is null&&p.VideoLimits==VideoPolicyLimits.None&&p.VideoProfile is null&&
        !p.RequestEncoderStatus&&p.EncoderStatus is null;
    public static VideoSettings Validate(VideoSettings settings)
    {
        if(settings is null||settings.FramesPerSecond is <5 or >144||settings.Bitrate is <MinimumBitrate or >MaximumBitrate||
            settings.Generation is <1 or >1_000_000||settings.MaximumHeight is not (null or 720 or 1080 or 1440 or 2160))
            throw new InvalidDataException("Invalid video settings");
        return settings;
    }
    public static (int Width, int Height) EncodedSize(int width, int height, int? maximumHeight)
    {
        if (width < 2 || height < 2 || maximumHeight is not (null or 720 or 1080 or 1440 or 2160))
            throw new ArgumentOutOfRangeException(nameof(maximumHeight), "Invalid video geometry");
        if (maximumHeight is not { } cap) return (width, height);
        int longEdge = cap * 16 / 9;
        var (widthCap, heightCap) = width >= height ? (longEdge, cap) : (cap, longEdge);
        if (width <= widthCap && height <= heightCap) return (width, height);
        if ((long)width * heightCap >= (long)height * widthCap)
            return (widthCap, Math.Max(2, (int)((long)height * widthCap / width) & ~1));
        return (Math.Max(2, (int)((long)width * heightCap / height) & ~1), heightCap);
    }
    public static bool ValidCommand(Packet p, bool allowScaling = false)=>p.Sequence>0&&p.VideoVersion==Version&&
        p.VideoSettings is{} settings&&(allowScaling||settings.MaximumHeight is null)&&Valid(settings)&&
        p==new Packet(RequestKind,p.Sequence,VideoVersion:Version,VideoSettings:settings);
    static bool Valid(VideoSettings settings){try{Validate(settings);return true;}catch(InvalidDataException){return false;}}
}

public sealed class HostVideoSettings
{
    readonly TimeProvider clock;
    readonly object sync = new();
    readonly VideoPolicy policy;
    VideoSettings current;
    VideoSettings? pending;
    long? lastRequest;
    long pendingSequence;
    VideoPolicyLimits pendingLimits;
    int generationBeforeUnsolicitedFallback;
    VideoPolicyLimits currentLimits;
    public VideoPolicyLimits InitialLimits { get; }
    public HostVideoSettings(TimeProvider? time = null, VideoPolicy? policy = null, VideoSettings? initialRequest = null)
    {
        clock = time ?? TimeProvider.System;
        this.policy = (policy ?? new()).Validate();
        if (!VideoSettingsProtocol.ValidInitialRequest(initialRequest, allowScaling: true))
            throw new InvalidDataException("Invalid initial video settings request");
        (current, InitialLimits) = this.policy.Apply(initialRequest ?? VideoSettingsProtocol.Default);
        currentLimits = InitialLimits;
    }
    public VideoSettings Current{get{lock(sync)return current;}}
    public VideoSettings? Pending{get{lock(sync)return pending;}}
    public void Request(Packet command)
    {
        if (!VideoSettingsProtocol.ValidCommand(command, allowScaling: true))
            throw new InvalidDataException("Invalid video settings request");
        var desired = command.VideoSettings!;
        lock(sync)
        {
            bool crossedFallback = desired.Generation == generationBeforeUnsolicitedFallback;
            if(pending is not null||desired.Generation!=current.Generation&&!crossedFallback||desired==current||current.Generation==1_000_000||lastRequest is{} last&&clock.GetElapsedTime(last)<TimeSpan.FromSeconds(1))throw new InvalidDataException("Video settings stale, pending or rate limited");
            (pending, pendingLimits) = policy.Apply(desired with { Generation = current.Generation + 1 });
            generationBeforeUnsolicitedFallback = 0;
            pendingSequence=command.Sequence;lastRequest=clock.GetTimestamp();
        }
    }
    public Packet Commit(VideoSettings settings)
    {
        VideoSettingsProtocol.Validate(settings);
        lock (sync)
        {
            if (settings != pending)
                throw new InvalidDataException("Video settings commit without matching request");
            var response = new Packet(VideoSettingsProtocol.StateKind, pendingSequence,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: settings, VideoLimits: pendingLimits);
            current = settings;
            currentLimits = pendingLimits;
            pending = null;
            pendingSequence = 0;
            return response;
        }
    }

    public Packet CommitFallback(VideoSettings encoded, EncoderFallbackReason reason)
    {
        lock (sync)
        {
            if (current.Generation == 1_000_000 || !VideoSettingsProtocol.IsRuntimeFallback(reason))
                throw new InvalidDataException("Invalid runtime encoder fallback");
            bool appliedRequest = pending == encoded;
            long sequence = appliedRequest ? pendingSequence : 0;
            if (appliedRequest)
            {
                currentLimits = pendingLimits;
                pending = null;
                pendingSequence = 0;
            }
            else
            {
                if (encoded != current)
                    throw new InvalidDataException("Runtime encoder fallback settings mismatch");
                // Control and media run independently. A request with the previous
                // generation may already be on its way when we publish this state.
                generationBeforeUnsolicitedFallback = pending is null ? current.Generation : 0;
                if (pending is not null)
                    pending = VideoSettingsProtocol.Validate(pending with { Generation = current.Generation + 2 });
            }
            current = VideoSettingsProtocol.Validate(encoded with { Generation = current.Generation + 1 });
            return new Packet(VideoSettingsProtocol.FallbackKind, sequence, Code: (int)reason,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: current, VideoLimits: currentLimits);
        }
    }
}

public sealed class ViewerVideoSettings(VideoSettings initial, TimeProvider? time = null,
    VideoPolicyLimits initialLimits = VideoPolicyLimits.None, bool allowScaling = false)
{
    readonly object sync=new();readonly TimeProvider clock=time??TimeProvider.System;
    VideoSettings current=VideoSettingsProtocol.Validate(initial);VideoSettings? pending;
    VideoPolicyLimits limits = initialLimits;
    VideoPolicy knownHostPolicy = RememberHostLimits(new(), initial, initialLimits);
    bool acknowledged,initialPresented,discardedUnconfirmedKeyFrame;long? lastAck;int lastPresented;long pendingSequence;
    (int Generation, EncoderFallbackReason Reason) runtimeFallback;
    EncoderFallbackReason presentedRuntimeFallback;
    public VideoSettings Current{get{lock(sync)return current;}}
    public VideoPolicyLimits Limits{get{lock(sync)return limits;}}
    public VideoSettings ApplyKnownHostLimits(VideoSettings desired)
    {
        lock (sync) return knownHostPolicy.Apply(desired).Settings;
    }

    // Host policy is fixed for the session. A later grant below a ceiling carries no flag.
    static VideoPolicy RememberHostLimits(VideoPolicy known, VideoSettings granted, VideoPolicyLimits clamped) =>
        clamped == VideoPolicyLimits.None ? known : known with
        {
            MaximumFramesPerSecond = clamped.HasFlag(VideoPolicyLimits.FrameRate) ? granted.FramesPerSecond : known.MaximumFramesPerSecond,
            MaximumBitrate = clamped.HasFlag(VideoPolicyLimits.Bitrate) ? granted.Bitrate : known.MaximumBitrate,
            MaximumHeight = clamped.HasFlag(VideoPolicyLimits.Resolution) ? granted.MaximumHeight : known.MaximumHeight
        };
    public bool Pending{get{lock(sync)return pending is not null;}}
    public EncoderFallbackReason PresentedRuntimeFallback
    {
        get
        {
            lock (sync) return presentedRuntimeFallback;
        }
    }
    public bool Ready{get{lock(sync)return current.Generation<1_000_000&&pending is null&&initialPresented&&lastPresented==current.Generation&&(lastAck is null||clock.GetElapsedTime(lastAck.Value)>=TimeSpan.FromSeconds(1));}}
    public VideoSettings Request(int fps,int bitrate) => Request(fps, bitrate, Current.MaximumHeight);
    public VideoSettings Request(int fps,int bitrate,int? maximumHeight)
    {
        lock(sync)
        {
            if(!Ready)throw new InvalidOperationException("Video settings not ready");
            if (!allowScaling && maximumHeight is not null) throw new InvalidOperationException("Video scaling was not negotiated");
            var request=VideoSettingsProtocol.Validate(new(fps,bitrate,current.Generation,maximumHeight));
            if(request==current||current.Generation==1_000_000)throw new InvalidOperationException("Video settings unchanged or exhausted");
            pending=request with{Generation=current.Generation+1};acknowledged=discardedUnconfirmedKeyFrame=false;return request;
        }
    }
    public void BindRequestSequence(long sequence)
    {
        lock (sync)
        {
            if (sequence <= 0 || pending is null || pendingSequence != 0)
                throw new InvalidDataException("Unexpected video settings request sequence");
            pendingSequence = sequence;
        }
    }

    public bool Receive(Packet packet)
    {
        bool fallback = packet.Kind == VideoSettingsProtocol.FallbackKind &&
            VideoSettingsProtocol.IsRuntimeFallback((EncoderFallbackReason)packet.Code) &&
            packet.Sequence >= 0;
        if (packet.VideoSettings is not { } state || !VideoPolicy.ValidLimits(packet.VideoLimits, state) ||
            packet != new Packet(fallback ? VideoSettingsProtocol.FallbackKind : VideoSettingsProtocol.StateKind,
                packet.Sequence, Code: fallback ? packet.Code : 0,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: state, VideoLimits: packet.VideoLimits))
            throw new InvalidDataException("Invalid video settings acknowledgement");
        VideoSettingsProtocol.Validate(state);
        lock (sync)
        {
            if (fallback && packet.Sequence == 0)
            {
                if (state != current with { Generation = current.Generation + 1 } || packet.VideoLimits != limits)
                    throw new InvalidDataException("Unexpected unsolicited encoder fallback");
                if (pending is not null && !acknowledged)
                    pending = pending with { Generation = state.Generation + 1 };
                else if (acknowledged)
                {
                    pending = null;
                    pendingSequence = 0;
                }
                current = state;
                runtimeFallback = (state.Generation, (EncoderFallbackReason)packet.Code);
                discardedUnconfirmedKeyFrame = false;
                return true;
            }
            if (pending is null || pending.Generation != state.Generation || pendingSequence == 0 ||
                pendingSequence != packet.Sequence || acknowledged)
                throw new InvalidDataException("Unexpected video settings acknowledgement");
            if (!VideoPolicy.ValidGrant(pending, state, packet.VideoLimits, allowScaling))
                throw new InvalidDataException("Video settings acknowledgement exceeds the request or contains inconsistent policy limits");
            current = state;
            limits = packet.VideoLimits;
            knownHostPolicy = RememberHostLimits(knownHostPolicy, state, limits);
            if (fallback) runtimeFallback = (state.Generation, (EncoderFallbackReason)packet.Code);
            acknowledged = true;
            lastAck = clock.GetTimestamp();
            return fallback || discardedUnconfirmedKeyFrame;
        }
    }
    public bool Accept(MediaFrame frame) => Accept(frame, out _);
    public bool Accept(MediaFrame frame, out int? maximumHeight)
    {
        lock(sync)
        {
            // A datagram may overtake more than one ordered control state.
            // Only a validated control state authorizes decoding a generation.
            if (frame.VideoGeneration is < 1 or > 1_000_000)
                throw new InvalidDataException("Invalid video generation");
            if (!acknowledged && pending?.Generation == frame.VideoGeneration && frame.KeyFrame)
                discardedUnconfirmedKeyFrame = true;
            var settings = current.Generation == frame.VideoGeneration ? current : null;
            maximumHeight = settings?.MaximumHeight;
            return frame.VideoGeneration>=lastPresented && settings is not null;
        }
    }
    public void Presented(MediaFrame frame)
    {
        lock(sync)
        {
            if(!Accept(frame))return;initialPresented=true;lastPresented=frame.VideoGeneration;
            if (runtimeFallback.Generation != 0 && lastPresented >= runtimeFallback.Generation)
            {
                presentedRuntimeFallback = runtimeFallback.Reason;
                runtimeFallback = default;
            }
            if (acknowledged && pending?.Generation == frame.VideoGeneration)
            {
                pending = null;
                pendingSequence = 0;
            }
        }
    }
}
