using RelaxDesk.Core.Media;

namespace RelaxDesk.Host.Media;

internal readonly record struct BlurExperiment(int ExtraFrames, int BufferMs)
{
    public static BlurExperiment Select(string? name, bool detailed, int gopSeconds, int ceiling,
        VideoRateControlPreference rate, bool hybrid)
    {
        if (!detailed || hybrid || gopSeconds != 0 || ceiling != 20_000_000) return default;
        return name switch
        {
            "B" => new(1, 0),
            "B2" => new(2, 0),
            _ when rate is not (VideoRateControlPreference.Auto or VideoRateControlPreference.ConstantBitrate) => default,
            "E1" => new(0, 750),
            "E2" => new(0, 500),
            "E3" => new(0, 1500),
            _ => default
        };
    }

    public static bool Candidate(MediaCodec codec, bool desktopChange, bool force, bool refresh,
        bool cached, bool hybridRefine, bool secure, bool hybrid) =>
        codec is MediaCodec.H264 or MediaCodec.Hevc && desktopChange && !force && !refresh &&
        !cached && !hybridRefine && !secure && !hybrid;

    public static bool CanReuse(bool acquired, bool current, int queueDepth, long? written, long sequence, bool labKeyInFlight = false) =>
        !acquired && current && queueDepth == 0 &&
        (written == sequence || labKeyInFlight && sequence > 1 && written == sequence - 1);

    public static bool Eligible(bool candidate, bool key, long? output, long input) =>
        candidate && key && output == input;

    // A nonzero source is the sequence of the qualifying key, never inferred from the count.
    public static void Cancel(ref long source, ref int pending)
    {
        if (source == 0) return;
        source = 0;
        pending = 0;
    }

    public static long Consume(ref long source, ref int pending)
    {
        long key = source;
        if (--pending == 0) source = 0;
        return key;
    }

    public static string BufferFields(uint requested, int setHr, uint? readback, int readHr)
    {
        string status = requested == 0 ? "not_attempted" : setHr != 0 ? "rejected" :
            readback is null ? "unknown" : readback != requested ? "clamped" : "matched";
        return $"buffer_requested_bytes={(requested == 0 ? "none" : requested.ToString())} " +
            $"buffer_set_hr={(requested == 0 ? "not_attempted" : $"0x{setHr:X8}")} " +
            $"buffer_readback_bytes={readback?.ToString() ?? "unknown"} buffer_read_hr=0x{readHr:X8} buffer_status={status}";
    }
}

internal readonly record struct VideoOutput(long Timestamp, int Bytes, ulong? Qp, long EncodeUs, bool Key);

// Single producer. No input history: force and refinement labels belong only to exact matches.
internal sealed class KeyFrameWindow(Action<string> log)
{
    private (long Encoder, long Display, int Video, int Target) _generation;
    private VideoOutput? _previous, _key, _first, _before;
    private long _index, _lastKeyIndex, _lastKeyMs, _gap, _gapMs, _sequence;
    private bool? _forced;
    private bool _eligible;
    private int _frames, _valid, _timed;
    private long _bytes, _maxUs;
    private ulong _maxQp;
    private double _sumQp;

    public void Begin(long encoder, long display, int video, int target)
    {
        var generation = (encoder, display, video, target);
        if (_generation == generation) return;
        // A rate update closes the QP sample, but the GOP still spans the change.
        if (_generation.Encoder == encoder && _generation.Display == display && _generation.Video == video)
        {
            Finish("bitrate");
            _generation = generation;
            _previous = null;
            return;
        }
        Finish("generation");
        _generation = generation;
        _previous = null;
        _index = _lastKeyIndex = 0;
    }

    public void Observe(VideoOutput output, bool? forced, long nowMs)
    {
        if (_previous is { } previous && output.Timestamp <= previous.Timestamp)
        {
            Finish("timestamp");
            _previous = null;
        }
        ++_index;
        if (output.Key)
        {
            Finish("next_key");
            _gap = _lastKeyIndex == 0 ? 0 : _index - _lastKeyIndex;
            _gapMs = _lastKeyIndex == 0 ? 0 : nowMs - _lastKeyMs;
            _lastKeyIndex = _index;
            _lastKeyMs = nowMs;
            _key = output;
            _before = _previous;
            _forced = forced;
            _sequence = 0;
            _eligible = false;
        }
        else if (_key is { } key)
        {
            long elapsed = output.Timestamp - key.Timestamp;
            if (elapsed <= TimeSpan.TicksPerMillisecond * 250)
            {
                _first ??= output;
                ++_frames;
                _bytes += output.Bytes;
                if (forced.HasValue)
                {
                    ++_timed;
                    _maxUs = Math.Max(_maxUs, output.EncodeUs);
                }
                if (output.Qp is { } qp)
                {
                    ++_valid;
                    _sumQp += qp;
                    _maxQp = Math.Max(_maxQp, qp);
                }
            }
            if (_frames == 16) Finish("frames");
            else if (elapsed >= TimeSpan.TicksPerMillisecond * 250) Finish("time");
        }
        _previous = output;
    }

    public void Published(long sequence, bool eligible)
    {
        _sequence = sequence;
        _eligible = eligible;
    }

    public void Idle(long nowMs)
    {
        if (_key.HasValue && nowMs - _lastKeyMs >= 250) Finish("idle");
    }

    public void Finish(string reason)
    {
        if (_key is not { } key) return;
        static string Value(object? value) => value?.ToString() ?? "unknown";
        var g = _generation;
        log($"encoder_key_window instance={g.Encoder} display={g.Display} video={g.Video} target={g.Target} " +
            $"sequence={(_sequence == 0 ? "unpublished" : _sequence.ToString())} timestamp={key.Timestamp} " +
            $"force={Value(_forced)} timestamp_match={_forced.HasValue} eligible={_eligible} gap_frames={_gap} gap_ms={_gapMs} " +
            $"previous_bytes={Value(_before?.Bytes)} previous_qp={Value(_before?.Qp)} key_bytes={key.Bytes} key_qp={Value(key.Qp)} key_us={(_forced.HasValue ? key.EncodeUs.ToString() : "unknown")} " +
            $"first_p_bytes={Value(_first?.Bytes)} first_p_qp={Value(_first?.Qp)} frames={_frames} qp_samples={_valid} " +
            $"qp_mean={(_valid == 0 ? "unknown" : FormattableString.Invariant($"{_sumQp / _valid:F2}"))} " +
            $"qp_max={(_valid == 0 ? "unknown" : _maxQp.ToString())} bytes={_bytes} max_us={(_timed == 0 ? "unknown" : _maxUs.ToString())} timed={_timed} empty={_frames == 0} end={reason}");
        _key = _first = _before = null;
        _frames = _valid = _timed = 0;
        _sumQp = _maxQp = 0;
        _bytes = _maxUs = 0;
    }
}
