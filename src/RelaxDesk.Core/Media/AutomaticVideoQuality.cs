using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Media;

public sealed record ConnectionQualitySample(double Seconds, double RttMilliseconds, long Frames, long MediaBytes,
    long ViewerDrops, int TransportRevision, VideoQueueStatistics? HostQueue = null, QuicSendStatistics? HostSend = null,
    int CpuLimitedHeight = 0, bool UsesDatagramVideo = false, bool Relay = false);

public enum AutomaticQualityPreference { Smoothness, Bandwidth }

// Uses existing authenticated heartbeat/media counters, never a synthetic bandwidth probe.
public sealed class AutomaticVideoQuality(AutomaticQualityPreference preference = AutomaticQualityPreference.Smoothness)
{
    private const double HostBackpressureWindowFraction = 0.20;
    private const int RecoveryWindowsRequired = 3;

    private ConnectionQualitySample? _previous;
    private VideoSettings? _recoveryLimit;
    private double _minimumRtt = double.MaxValue, _lastChange = double.NegativeInfinity;
    private int _badWindows, _healthyWindows, _cpuLimitedWindows, _recoveryWindows;
    private bool _recoveryProbe;
    private double _lossFloor, _quietRtt, _quietLoss;
    private int _quietWindows;
    private ConnectionQualitySample? _shortWindow;
    private int _slowWindows, _lateSamples;
    private double _shortFloor = double.PositiveInfinity;

    // Fast path for a moving desktop on a narrow link. Do not infer a slow
    // connection from silence, one retransmission, or a stable long RTT.
    public VideoSettings? ObserveNarrowLink(ConnectionQualitySample sample, VideoSettings current, bool allowScaling)
    {
        if (!double.IsFinite(sample.Seconds) || !double.IsFinite(sample.RttMilliseconds) ||
            sample.RttMilliseconds <= 0 || sample.Frames < 0 || sample.MediaBytes < 0) return null;
        var prior = _shortWindow;
        if (prior == null || sample.TransportRevision != prior.TransportRevision ||
            sample.UsesDatagramVideo != prior.UsesDatagramVideo || sample.Relay != prior.Relay ||
            sample.Seconds < prior.Seconds || sample.Seconds - prior.Seconds > 6 ||
            sample.Frames < prior.Frames || sample.MediaBytes < prior.MediaBytes)
        {
            _shortWindow = sample;
            _lateSamples = _slowWindows = 0;
            _shortFloor = sample.RttMilliseconds;
            return null;
        }
        _shortFloor = Math.Min(_shortFloor, sample.RttMilliseconds);
        if (sample.RttMilliseconds > _shortFloor + 22) _lateSamples++;
        double seconds = sample.Seconds - prior.Seconds;
        if (seconds < .5) return null;
        _shortWindow = sample;
        double bits = (sample.MediaBytes - prior.MediaBytes) * 8d / seconds;
        double fps = (sample.Frames - prior.Frames) / seconds;
        bool backlog = sample.HostQueue is { } q && prior.HostQueue is { } old &&
            (q.BackpressureMilliseconds - old.BackpressureMilliseconds > 100 * seconds || q.Dropped > old.Dropped);
        bool late = _lateSamples >= 2 || (seconds >= 1 && _lateSamples > 0);
        _lateSamples = 0;
        // Low activity at the path's normal RTT can be a mostly static desktop.
        // Require independent evidence of pressure before taking the fast cut.
        bool queued = sample.HostQueue is { Depth: > 0 } && prior.HostQueue is { Depth: > 0 };
        bool slow = bits is >= 50_000 and <= 1_200_000 && fps > 0 &&
            (late || backlog || (queued && sample.RttMilliseconds >= 120 && fps < current.FramesPerSecond * .6));
        _slowWindows = slow ? _slowWindows + 1 : 0;
        if (_slowWindows < 2 || sample.Seconds - _lastChange < 10) return null;
        int bitrate = Math.Max(VideoSettingsProtocol.MinimumBitrate,
            Math.Min(current.Bitrate / 2, (int)Math.Min(360_000, bits * .65)));
        int cadence = Math.Max(5, Math.Min(current.FramesPerSecond / 2, bitrate / 45000));
        var target = current with
        {
            FramesPerSecond = cadence, Bitrate = bitrate,
            MaximumHeight = allowScaling ? 720 : current.MaximumHeight
        };
        if (target == current) return null;
        _recoveryLimit ??= current;
        _recoveryProbe = false;
        _previous = null;
        _slowWindows = 0;
        _lastChange = sample.Seconds;
        return target;
    }

    public static VideoSettings Initial(int fpsCeiling, int bitrateCeiling, int generation, bool allowScaling = false,
        AutomaticQualityPreference preference = AutomaticQualityPreference.Smoothness)
    {
        int bitrate = Math.Min(preference == AutomaticQualityPreference.Bandwidth ? 4_000_000 : 8_000_000, bitrateCeiling);
        return VideoSettingsProtocol.Validate(new(Math.Min(30, fpsCeiling), bitrate, generation,
            allowScaling ? HeightForBitrate(bitrate) : null));
    }

    // A confirmed slow probe can arrive before the regular sampler has any media bytes.
    internal VideoSettings? ReduceAfterStall(double seconds, VideoSettings current, bool allowScaling)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds - _lastChange < 15) return null;
        int bitrate = Math.Max(VideoSettingsProtocol.MinimumBitrate, current.Bitrate / 2);
        int fps = Math.Max(5, current.FramesPerSecond * 3 / 4);
        int? height = current.MaximumHeight;
        if (allowScaling && HeightForBitrate(bitrate) is int limit)
            height = Math.Min(height ?? limit, limit);
        var target = current with { FramesPerSecond = fps, Bitrate = bitrate, MaximumHeight = height };
        if (current == target) return null;
        _recoveryLimit ??= current;
        _recoveryProbe = false;
        _badWindows = _healthyWindows = _quietWindows = _cpuLimitedWindows = _recoveryWindows = 0;
        _lastChange = seconds;
        return target;
    }

    public VideoSettings? Observe(ConnectionQualitySample sample, VideoSettings current, int fpsCeiling, int bitrateCeiling,
        bool allowScaling = false)
    {
        VideoSettingsProtocol.Validate(current);
        VideoSettingsProtocol.Validate(new(fpsCeiling, bitrateCeiling, current.Generation));
        if (!double.IsFinite(sample.Seconds) || !double.IsFinite(sample.RttMilliseconds) || sample.Seconds < 0 ||
            sample.TransportRevision < 0 || sample.RttMilliseconds < 0 || sample.Frames < 0 || sample.MediaBytes < 0 || sample.ViewerDrops < 0 ||
            sample.HostQueue is { IsValid: false } || sample.HostSend is { IsValid: false } || sample.CpuLimitedHeight < 0) return null;
        var before = _previous;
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
                _recoveryProbe = false;
            _previous = sample;
            _minimumRtt = sample.RttMilliseconds;
            _badWindows = _healthyWindows = _quietWindows = _cpuLimitedWindows = _recoveryWindows = 0;
            _lossFloor = 0;
            return null;
        }
        double seconds = sample.Seconds - before.Seconds;
        if (seconds < 4) return null;
        _previous = sample;
        _minimumRtt = Math.Min(_minimumRtt, sample.RttMilliseconds);
        // A long suspend or an idle desktop supplies no useful capacity evidence.
        long frames = sample.Frames - before.Frames;
        if (seconds > 15 || frames == 0 || sample.MediaBytes == before.MediaBytes)
        { _badWindows = _healthyWindows = _quietWindows = _cpuLimitedWindows = _recoveryWindows = 0; return null; }
        double loss = 0;
        bool lossMeasured = false;
        if (sample.HostSend is { } sent && before.HostSend is { } old && sent.SentPackets - old.SentPackets >= 16)
        {
            loss = (double)(sent.EstimatedLostPackets - old.EstimatedLostPackets) / (sent.SentPackets - old.SentPackets);
            lossMeasured = true;
            _lossFloor = Math.Min(_lossFloor, loss);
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
            if (_quietWindows == 0 || Math.Abs(sample.RttMilliseconds - _quietRtt) > 8 || Math.Abs(loss - _quietLoss) > .01)
            {
                _quietRtt = sample.RttMilliseconds;
                _quietLoss = loss;
                _quietWindows = 0;
            }
            _quietWindows = Math.Min(4, _quietWindows + 1);
            if (_quietWindows == 4)
            {
                _minimumRtt = Math.Max(_minimumRtt, Math.Min(_quietRtt, sample.RttMilliseconds));
                if (lossMeasured && loss >= .04 && _quietLoss >= .04)
                    _lossFloor = Math.Min(_quietLoss, loss);
            }
        }
        else _quietWindows = 0;
        bool delayed = sample.RttMilliseconds >= 1000 ||
            sample.RttMilliseconds > _minimumRtt * 1.8 && sample.RttMilliseconds - _minimumRtt > 40;
        bool congestedLoss = loss >= .05 && loss - _lossFloor >= .02;
        bool bad = delayed || congestedLoss || hostBackpressure || hostDrops || viewerPressure;
        bool cpuLimited = allowScaling && sample.CpuLimitedHeight > 0;
        _cpuLimitedWindows = cpuLimited ? Math.Min(2, _cpuLimitedWindows + 1) : 0;
        _badWindows = bad ? _badWindows + 1 : 0;
        bool healthy = !bad && !cpuLimited && loss <= .01 && sample.RttMilliseconds <= _minimumRtt + 30;
        _healthyWindows = healthy ? _healthyWindows + 1 : 0;
        if (bad && _recoveryProbe) _recoveryLimit = null;

        int fps = current.FramesPerSecond, bitrate = current.Bitrate;
        int recoveryFps = Math.Min(fpsCeiling, _recoveryLimit?.FramesPerSecond ?? fps);
        int recoveryBitrate = Math.Min(bitrateCeiling, _recoveryLimit?.Bitrate ?? bitrate);
        if (_recoveryLimit is not null)
        {
            // Require enough moving video to exercise delivery at the current target.
            bool receiving = frames >= fps * seconds / 2 && sample.MediaBytes - before.MediaBytes >= bitrate * seconds / 32;
            bool clearQueue = sample.HostQueue is { Depth: 0 } clear && before.HostQueue is { } previousQueue &&
                clear.Dropped == previousQueue.Dropped &&
                clear.BackpressureMilliseconds - previousQueue.BackpressureMilliseconds <= seconds * 10;
            bool stableDatagrams = !sample.UsesDatagramVideo ||
                (lossMeasured && loss <= .002 && sample.HostSend?.RttMicroseconds is uint senderRtt &&
                 before.HostSend?.RttMicroseconds is uint previousRtt && senderRtt <= previousRtt + Math.Max(8_000, previousRtt * .25));
            _recoveryWindows = healthy && receiving && clearQueue && stableDatagrams && sample.ViewerDrops == before.ViewerDrops
                ? _recoveryWindows + 1 : 0;
            if (_recoveryWindows >= RecoveryWindowsRequired && fps >= recoveryFps && bitrate >= recoveryBitrate)
            {
                _recoveryLimit = null;
                _recoveryProbe = false;
            }
        }
        if (sample.Seconds - _lastChange < 10) return null;
        bool saveBandwidth = preference == AutomaticQualityPreference.Bandwidth;
        bool reducingForCongestion = _badWindows >= 2;
        if (reducingForCongestion)
        {
            if (!_recoveryProbe) _recoveryLimit ??= current;
            fps = Math.Max(5, fps * 3 / 4);
            bitrate = Math.Max(VideoSettingsProtocol.MinimumBitrate, saveBandwidth ? bitrate / 2 : bitrate * 3 / 4);
        }
        else if (_cpuLimitedWindows >= 2 && sample.CpuLimitedHeight > 720)
        {
            int height = sample.CpuLimitedHeight switch { <= 1080 => 720, <= 1440 => 1080, <= 2160 => 1440, _ => 2160 };
            if (current.MaximumHeight is int currentHeight && height >= currentHeight) return null;
            _cpuLimitedWindows = 0;
            _lastChange = sample.Seconds;
            return current with { MaximumHeight = height };
        }
        else if (_recoveryLimit is not null && _recoveryWindows >= RecoveryWindowsRequired)
        {
            fps = Math.Max(fps, Math.Min(recoveryFps, fps + Math.Max(5, fps / 4)));
            bitrate = Math.Max(bitrate, Math.Min(recoveryBitrate, bitrate + Math.Max(250_000, bitrate / 2)));
            _recoveryProbe = true;
        }
        else if (_healthyWindows >= (saveBandwidth ? 8 : 6))
        {
            fps = Math.Min(fpsCeiling, fps + Math.Max(5, fps / 4));
            bitrate = Math.Min(bitrateCeiling, bitrate + Math.Max(250_000, bitrate / (saveBandwidth ? 8 : 4)));
            _recoveryLimit = null;
            _recoveryProbe = false;
        }
        else return null;
        fps = Math.Min(fps, fpsCeiling); bitrate = Math.Min(bitrate, bitrateCeiling);
        _badWindows = _healthyWindows = _recoveryWindows = 0;
        int? heightTarget = allowScaling ? HeightForBitrate(bitrate) : null;
        if (allowScaling && (reducingForCongestion || cpuLimited) && current.MaximumHeight is int limit)
            heightTarget = Math.Min(heightTarget ?? limit, limit);
        var target = new VideoSettings(fps, bitrate, current.Generation, heightTarget);
        if (target == current) return null;
        _lastChange = sample.Seconds;
        return target;
    }

    private static int? HeightForBitrate(int bitrate) => bitrate switch
    {
        < 5_000_000 => 720,
        < 12_000_000 => 1080,
        < 20_000_000 => 1440,
        < 35_000_000 => 2160,
        _ => null
    };
}
