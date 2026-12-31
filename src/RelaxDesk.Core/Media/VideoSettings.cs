using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Media;

public enum NetworkRefresh { Configured, Weak, Stable }

public sealed record VideoSettings(int FramesPerSecond,int Bitrate,int Generation,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? MaximumHeight = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    NetworkRefresh Refresh = NetworkRefresh.Configured)
{
    public int GopSeconds(int configured) => Refresh switch
    {
        NetworkRefresh.Weak => 3,
        NetworkRefresh.Stable => VideoProfile.MaximumGopSeconds,
        _ => configured
    };
}
public static class VideoSettingsProtocol
{
    public const int Version = 7;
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
        settings is null || settings.Refresh == NetworkRefresh.Configured && settings.Generation == 1 && (allowScaling || settings.MaximumHeight is null) && Valid(settings);
    public static bool Empty(Packet p)=>p.VideoVersion==0&&p.VideoSettings is null&&p.VideoLimits==VideoPolicyLimits.None&&p.VideoProfile is null&&
        !p.RequestEncoderStatus&&p.EncoderStatus is null;
    public static VideoSettings Validate(VideoSettings settings)
    {
        if(settings is null||!Enum.IsDefined(settings.Refresh)||settings.FramesPerSecond is <5 or >144||settings.Bitrate is <MinimumBitrate or >MaximumBitrate||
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

    private static bool Valid(VideoSettings settings){try{Validate(settings);return true;}catch(InvalidDataException){return false;}}
}

public sealed class HostVideoSettings
{
    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private readonly VideoPolicy _policy;
    private VideoSettings _current;
    private VideoSettings? _pending;
    private long? _lastRequest;
    private long _pendingSequence;
    private VideoPolicyLimits _pendingLimits;
    private int _generationBeforeUnsolicitedFallback;
    private VideoPolicyLimits _currentLimits;
    public VideoPolicyLimits InitialLimits { get; }
    public HostVideoSettings(TimeProvider? time = null, VideoPolicy? policy = null, VideoSettings? initialRequest = null)
    {
        _clock = time ?? TimeProvider.System;
        _policy = (policy ?? new()).Validate();
        if (!VideoSettingsProtocol.ValidInitialRequest(initialRequest, allowScaling: true))
            throw new InvalidDataException("Invalid initial video settings request");
        (_current, InitialLimits) = _policy.Apply(initialRequest ?? VideoSettingsProtocol.Default);
        _currentLimits = InitialLimits;
    }
    public VideoSettings Current{get{lock(_sync)return _current;}}
    public VideoSettings? Pending{get{lock(_sync)return _pending;}}
    public void Request(Packet command)
    {
        if (!VideoSettingsProtocol.ValidCommand(command, allowScaling: true))
            throw new InvalidDataException("Invalid video settings request");
        var desired = command.VideoSettings!;
        lock(_sync)
        {
            bool crossedFallback = desired.Generation == _generationBeforeUnsolicitedFallback;
            if(_pending is not null||desired.Generation!=_current.Generation&&!crossedFallback||desired==_current||_current.Generation==1_000_000||_lastRequest is{} last&&_clock.GetElapsedTime(last)<TimeSpan.FromSeconds(1))throw new InvalidDataException("Video settings stale, pending or rate limited");
            (_pending, _pendingLimits) = _policy.Apply(desired with { Generation = _current.Generation + 1 });
            _generationBeforeUnsolicitedFallback = 0;
            _pendingSequence=command.Sequence;_lastRequest=_clock.GetTimestamp();
        }
    }
    public Packet Commit(VideoSettings settings)
    {
        VideoSettingsProtocol.Validate(settings);
        lock (_sync)
        {
            if (settings != _pending)
                throw new InvalidDataException("Video settings commit without matching request");
            var response = new Packet(VideoSettingsProtocol.StateKind, _pendingSequence,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: settings, VideoLimits: _pendingLimits);
            _current = settings;
            _currentLimits = _pendingLimits;
            _pending = null;
            _pendingSequence = 0;
            return response;
        }
    }

    public Packet CommitFallback(VideoSettings encoded, EncoderFallbackReason reason)
    {
        lock (_sync)
        {
            if (_current.Generation == 1_000_000 || !VideoSettingsProtocol.IsRuntimeFallback(reason))
                throw new InvalidDataException("Invalid runtime encoder fallback");
            bool appliedRequest = _pending == encoded;
            long sequence = appliedRequest ? _pendingSequence : 0;
            if (appliedRequest)
            {
                _currentLimits = _pendingLimits;
                _pending = null;
                _pendingSequence = 0;
            }
            else
            {
                if (encoded != _current)
                    throw new InvalidDataException("Runtime encoder fallback settings mismatch");
                // Control and media run independently. A request with the previous
                // generation may already be on its way when we publish this state.
                _generationBeforeUnsolicitedFallback = _pending is null ? _current.Generation : 0;
                if (_pending is not null)
                    _pending = VideoSettingsProtocol.Validate(_pending with { Generation = _current.Generation + 2 });
            }
            _current = VideoSettingsProtocol.Validate(encoded with { Generation = _current.Generation + 1 });
            return new Packet(VideoSettingsProtocol.FallbackKind, sequence, Code: (int)reason,
                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: _current, VideoLimits: _currentLimits);
        }
    }
}

public sealed class ViewerVideoSettings(VideoSettings initial, TimeProvider? time = null,
    VideoPolicyLimits initialLimits = VideoPolicyLimits.None, bool allowScaling = false)
{
    private readonly object _sync=new();
    private readonly TimeProvider _clock=time??TimeProvider.System;
    private VideoSettings _current=VideoSettingsProtocol.Validate(initial);
    private VideoSettings? _pending;
    private VideoPolicyLimits _limits = initialLimits;
    private VideoPolicy _knownHostPolicy = RememberHostLimits(new(), initial, initialLimits);
    private bool _acknowledged,_initialPresented,_discardedUnconfirmedKeyFrame;
    private long? _lastAck;
    private int _lastPresented;
    private long _pendingSequence;
    private (int Generation, EncoderFallbackReason Reason) _runtimeFallback;
    private EncoderFallbackReason _presentedRuntimeFallback;
    public VideoSettings Current{get{lock(_sync)return _current;}}
    public VideoPolicyLimits Limits{get{lock(_sync)return _limits;}}
    public VideoSettings ApplyKnownHostLimits(VideoSettings desired)
    {
        lock (_sync) return _knownHostPolicy.Apply(desired).Settings;
    }

    // Host policy is fixed for the session. A later grant below a ceiling carries no flag.
    private static VideoPolicy RememberHostLimits(VideoPolicy known, VideoSettings granted, VideoPolicyLimits clamped) =>
        clamped == VideoPolicyLimits.None ? known : known with
        {
            MaximumFramesPerSecond = clamped.HasFlag(VideoPolicyLimits.FrameRate) ? granted.FramesPerSecond : known.MaximumFramesPerSecond,
            MaximumBitrate = clamped.HasFlag(VideoPolicyLimits.Bitrate) ? granted.Bitrate : known.MaximumBitrate,
            MaximumHeight = clamped.HasFlag(VideoPolicyLimits.Resolution) ? granted.MaximumHeight : known.MaximumHeight
        };
    public bool Pending{get{lock(_sync)return _pending is not null;}}
    public EncoderFallbackReason PresentedRuntimeFallback
    {
        get
        {
            lock (_sync) return _presentedRuntimeFallback;
        }
    }
    public bool Ready{get{lock(_sync)return _current.Generation<1_000_000&&_pending is null&&_initialPresented&&_lastPresented==_current.Generation&&(_lastAck is null||_clock.GetElapsedTime(_lastAck.Value)>=TimeSpan.FromSeconds(1));}}
    public VideoSettings Request(int fps,int bitrate) => Request(fps, bitrate, Current.MaximumHeight);
    public VideoSettings Request(int fps,int bitrate,int? maximumHeight, NetworkRefresh? refresh = null)
    {
        lock(_sync)
        {
            if(!Ready)throw new InvalidOperationException("Video settings not ready");
            if (!allowScaling && maximumHeight is not null) throw new InvalidOperationException("Video scaling was not negotiated");
            var request=VideoSettingsProtocol.Validate(new(fps,bitrate,_current.Generation,maximumHeight,refresh ?? _current.Refresh));
            if(request==_current||_current.Generation==1_000_000)throw new InvalidOperationException("Video settings unchanged or exhausted");
            _pending=request with{Generation=_current.Generation+1};_acknowledged=_discardedUnconfirmedKeyFrame=false;return request;
        }
    }
    public void BindRequestSequence(long sequence)
    {
        lock (_sync)
        {
            if (sequence <= 0 || _pending is null || _pendingSequence != 0)
                throw new InvalidDataException("Unexpected video settings request sequence");
            _pendingSequence = sequence;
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
        lock (_sync)
        {
            if (fallback && packet.Sequence == 0)
            {
                if (state != _current with { Generation = _current.Generation + 1 } || packet.VideoLimits != _limits)
                    throw new InvalidDataException("Unexpected unsolicited encoder fallback");
                if (_pending is not null && !_acknowledged)
                    _pending = _pending with { Generation = state.Generation + 1 };
                else if (_acknowledged)
                {
                    _pending = null;
                    _pendingSequence = 0;
                }
                _current = state;
                _runtimeFallback = (state.Generation, (EncoderFallbackReason)packet.Code);
                _discardedUnconfirmedKeyFrame = false;
                return true;
            }
            if (_pending is null || _pending.Generation != state.Generation || _pendingSequence == 0 ||
                _pendingSequence != packet.Sequence || _acknowledged)
                throw new InvalidDataException("Unexpected video settings acknowledgement");
            if (!VideoPolicy.ValidGrant(_pending, state, packet.VideoLimits, allowScaling))
                throw new InvalidDataException("Video settings acknowledgement exceeds the request or contains inconsistent policy limits");
            _current = state;
            _limits = packet.VideoLimits;
            _knownHostPolicy = RememberHostLimits(_knownHostPolicy, state, _limits);
            if (fallback) _runtimeFallback = (state.Generation, (EncoderFallbackReason)packet.Code);
            _acknowledged = true;
            _lastAck = _clock.GetTimestamp();
            return fallback || _discardedUnconfirmedKeyFrame;
        }
    }
    public bool Accept(MediaFrame frame) => Accept(frame, out _);
    public bool Accept(MediaFrame frame, out int? maximumHeight)
    {
        lock(_sync)
        {
            // A datagram may overtake more than one ordered control state.
            // Only a validated control state authorizes decoding a generation.
            if (frame.VideoGeneration is < 1 or > 1_000_000)
                throw new InvalidDataException("Invalid video generation");
            if (!_acknowledged && _pending?.Generation == frame.VideoGeneration && frame.KeyFrame)
                _discardedUnconfirmedKeyFrame = true;
            var settings = _current.Generation == frame.VideoGeneration ? _current : null;
            maximumHeight = settings?.MaximumHeight;
            return frame.VideoGeneration>=_lastPresented && settings is not null;
        }
    }
    public void Presented(MediaFrame frame)
    {
        lock(_sync)
        {
            if(!Accept(frame))return;_initialPresented=true;_lastPresented=frame.VideoGeneration;
            if (_runtimeFallback.Generation != 0 && _lastPresented >= _runtimeFallback.Generation)
            {
                _presentedRuntimeFallback = _runtimeFallback.Reason;
                _runtimeFallback = default;
            }
            if (_acknowledged && _pending?.Generation == frame.VideoGeneration)
            {
                _pending = null;
                _pendingSequence = 0;
            }
        }
    }
}
