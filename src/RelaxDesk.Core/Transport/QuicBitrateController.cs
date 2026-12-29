using RelaxDesk.Core.Audio;

namespace RelaxDesk.Core.Transport;

// Samples are consecutive windows of cumulative MsQuic sender counters.
// One worker records samples. The encoder reads the latest scale.
// This loop only lowers the encoder target below the negotiated ceiling. MsQuic
// keeps its own congestion control; this controller never sends above it.
public sealed class QuicBitrateController
{
    // Lowest target the policy requests. It matches the lowest bitrate the native
    // encoder accepts (rd_encoder_create / rd_encoder_set_bitrate) and stays
    // independent of the user-facing VideoSettings minimum.
    public const int PolicyFloor = 100_000;
    // Below this budget per frame, lower the frame rate instead of starving each frame.
    public const int MinimumBitsPerFrame = 16_000;
    public const int MinimumFramesPerSecond = 5;
    private const int FullScale = 1000;
    private const int MinimumScale = 25;

    private const int MinimumPackets = 16, MaximumSamplesPerWindow = 4;
    // RTT growth above the path floor indicates queueing. It blocks upgrades but
    // never cuts the target by itself, so it cannot fight QUIC congestion control.
    private const uint RttInflationMicroseconds = 40_000;
    private QuicSendStatistics? _previous;
    private int _badWindows, _healthyWindows, _severeWindows, _samplesInWindow;
    private int _scale = FullScale;
    public int AudioBitrate { get; private set; } = 128_000;
    public int AudioLossPercent { get; private set; }
    private uint _minimumRtt = uint.MaxValue;
    private bool _windowDelayed;
    private int _pressureWindows;
    // The capture queue survives a media handoff. Packet loss, RTT, audio
    // and send credit still belong to a single QUIC connection.
    private readonly ProducerBudget _producer;
    public QuicBitrateController() : this(new ProducerBudget()) { }
    private QuicBitrateController(ProducerBudget producer) => _producer = producer;
    public QuicBitrateController CreateRecoveryController() => new(_producer);
    public void ObserveProducerWait(long nowMs, long waitMs, long sequence) =>
        _producer.Observe(nowMs, waitMs, sequence);
    public void OnCreditTimeout() => _producer.OnCreditTimeout();

    private sealed class ProducerBudget
    {
        private readonly Lock _sync = new();
        private long _waitMs, _sequence, _sampleMs;
        private int _queueScale = FullScale, _blockedWindows, _heavyWindows, _clearWindows;
        public int Scale => Volatile.Read(ref _queueScale);

        public void OnCreditTimeout()
        {
            lock (_sync)
            {
                // Back off before the standby key frame. Repeated failures can
                // arrive before a complete quality window has been sampled.
                Volatile.Write(ref _queueScale, Math.Max(250, _queueScale / 2));
                _blockedWindows = _heavyWindows = _clearWindows = 0;
            }
        }

        public void Observe(long nowMs, long waitMs, long sequence)
        {
            lock (_sync) ObserveWindow(nowMs, waitMs, sequence);
        }

        // Native send credit can limit throughput
        // without a single lost packet. Keep this cap separate from loss control.
        private void ObserveWindow(long nowMs, long waitMs, long sequence)
        {
            long elapsed = nowMs - _sampleMs, blocked = waitMs - _waitMs, frames = sequence - _sequence;
            bool first = _sequence == 0;
            (_sampleMs, _waitMs, _sequence) = (nowMs, waitMs, sequence);
            if (first || elapsed is < 750 or > 2000 || blocked < 0 || frames < 5)
            {
                _blockedWindows = _heavyWindows = _clearWindows = 0;
                return;
            }
            _blockedWindows = blocked >= elapsed / 8 ? _blockedWindows + 1 : 0;
            _heavyWindows = blocked >= elapsed / 4 ? _heavyWindows + 1 : 0;
            _clearWindows = blocked <= elapsed / 50 ? _clearWindows + 1 : 0;
            if (_blockedWindows >= 2)
            {
                // Sustained capture stalls can exhaust the normal 56% cap.
                // A milder backlog must never raise a previously reduced target.
                int floor = _heavyWindows >= 2 ? 250 : 560;
                Volatile.Write(ref _queueScale, Math.Min(_queueScale, Math.Max(floor, _queueScale * 3 / 4)));
                _blockedWindows = _heavyWindows = 0;
            }
            else if (_clearWindows >= 8)
            {
                Volatile.Write(ref _queueScale, Math.Min(FullScale, _queueScale + 50));
                _clearWindows = 0;
            }
        }
    }

    // Never exceeds the ceiling; never below min(PolicyFloor, ceiling).
    public int Target(int ceiling) => TargetWithCause(ceiling).Bitrate;

    public (int Bitrate, bool QueueOnly) TargetWithCause(int ceiling, bool standby = false)
    {
        if (ceiling <= 0) return (0, false);
        int scale = standby ? FullScale : Volatile.Read(ref _scale);
        bool unconstrained = scale == FullScale;
        // A queue correction must not lower the frame-rate cap on thin links.
        if (ceiling >= 5_000_000)
        {
            // Preserve the previous thin-link minimum (56% of 5 Mbit/s).
            int queueScale = Math.Max(_producer.Scale,
                (int)((2_800_000L * FullScale + ceiling - 1) / ceiling));
            scale = Math.Min(scale, queueScale);
        }
        long scaled = (long)ceiling * scale / FullScale;
        return ((int)Math.Clamp(scaled, Math.Min(PolicyFloor, ceiling), ceiling), unconstrained && scale < FullScale);
    }

    // Frame-rate cap when the adapted target is too small for the requested rate.
    public static int FramesPerSecond(int requested, int targetBitrate)
    {
        if (requested <= MinimumFramesPerSecond) return requested;
        return Math.Clamp(targetBitrate / MinimumBitsPerFrame, MinimumFramesPerSecond, requested);
    }

    public bool PreferReliableMedia => _severeWindows >= 6;
    public bool UnderLoss => _badWindows > 0 || _severeWindows > 0;

    // A single IDR can exceed the entire native send pool. Bound the initial
    // burst on both the first path and every new recovery connection.
    public const int InitialSendLimit = 64;

    // Acknowledgements release native send credit. A congested but live path
    // can take longer than 180 ms for one RTT. Cap jitter and the total wait
    // independently of the enclosing frame deadline.
    public static int CreditWaitMilliseconds(QuicPathStatistics? path)
    {
        if (path is not { RttMicroseconds: > 0 } sample) return 180;
        long variation = Math.Min(sample.RttVariationMicroseconds, 50_000u);
        return (int)Math.Clamp((sample.RttMicroseconds + 4L * variation + 999) / 1000, 180, 450);
    }

    // Native credit is returned on final disposition, not on socket send.
    // Budget one baseline RTT plus a small burst, never the inflated RTT:
    // 248 packets would put ~119 ms of video ahead of input at 20 Mbit/s.
    public int RecommendedVideoSendLimit(int ceiling, uint rttMicroseconds)
    {
        const int FullLimit = 248;
        const int MinLimit = 32;
        if (ceiling <= 0) return FullLimit;
        var (target, queueOnly) = TargetWithCause(ceiling);
        // Producer wait can itself result from too little ACK credit. Cutting
        // both the encoder and the window on that same signal feeds the stall.
        bool pressure = UnderLoss || _windowDelayed || _pressureWindows > 0 || (!queueOnly && target < ceiling);
        if (queueOnly && !pressure) target = ceiling;
        if (_minimumRtt == uint.MaxValue && !pressure) return InitialSendLimit;
        uint baseline = _minimumRtt == uint.MaxValue ? rttMicroseconds : _minimumRtt;
        double windowSeconds = Math.Min(baseline, 500_000u) / 1_000_000d + (pressure ? 0.008 : 0.025);
        return Math.Clamp((int)Math.Ceiling(target * windowSeconds / (8d * 1200d)), MinLimit, FullLimit);
    }

    public void Observe(QuicPathStatistics path)
    {
        if (path.Send is { } send) Observe(send, path.RttMicroseconds);
    }

    public void Observe(QuicSendStatistics sample, uint rttMicroseconds = 0)
    {
        if (!sample.IsValid) return;
        var before = _previous;
        if (before is null || sample.SentPackets < before.SentPackets)
        {
            _previous = sample;
            _badWindows = _healthyWindows = _severeWindows = _samplesInWindow = 0;
            _minimumRtt = uint.MaxValue;
            _windowDelayed = false;
            _pressureWindows = 0;
            ObserveRtt(rttMicroseconds);
            return;
        }
        ObserveRtt(rttMicroseconds);
        ulong sent = sample.SentPackets - before.SentPackets;
        ++_samplesInWindow;
        if (sent < MinimumPackets && _samplesInWindow < MaximumSamplesPerWindow) return;
        _previous = sample;
        _samplesInWindow = 0;
        bool delayed = _windowDelayed;
        _windowDelayed = false;
        // The sender asks for credit after Observe returns. Retain the signal
        // through the completed window and require clean samples to reopen.
        if (delayed) _pressureWindows = 3;
        else if (sent >= MinimumPackets && _pressureWindows > 0) _pressureWindows--;
        // Too few packets is no evidence of health; never upgrade on silence.
        if (sent < MinimumPackets) { _badWindows = _healthyWindows = _severeWindows = 0; return; }
        ulong lost = sample.EstimatedLostPackets > before.EstimatedLostPackets
            ? sample.EstimatedLostPackets - before.EstimatedLostPackets : 0;
        double ratio = (double)lost / sent;
        _severeWindows = ratio >= 0.25 ? Math.Min(_severeWindows + 1, 6) : 0;
        _badWindows = ratio >= 0.05 ? _badWindows + 1 : 0;
        _healthyWindows = ratio <= 0.01 && !delayed ? _healthyWindows + 1 : 0;
        if (_badWindows >= 2)
        {
            Volatile.Write(ref _scale, Math.Max(MinimumScale, _scale * 3 / 4));
            _badWindows = 0;
        }
        else if (_healthyWindows >= 6)
        {
            Volatile.Write(ref _scale, Math.Min(FullScale, _scale + 100));
            _healthyWindows = 0;
        }
        UpdateAudioAdaptation(ratio);
    }

    private void UpdateAudioAdaptation(double lossRatio)
    {
        int scale = Volatile.Read(ref _scale);
        if (lossRatio >= 0.01)
            AudioLossPercent = Math.Max(AudioLossPercent,
                Math.Clamp((int)Math.Ceiling(lossRatio * 100), 2, SystemAudioFormat.MaximumOpusLossPercent));
        else if (_healthyWindows >= 2)
            AudioLossPercent = 0;
        else
            AudioLossPercent = Math.Max(0, AudioLossPercent - 4);

        AudioBitrate = scale <= 250 || lossRatio >= 0.10 ? SystemAudioFormat.MinimumOpusBitrate
            : scale <= 500 || lossRatio >= 0.05 ? 48_000
            : scale <= 750 || lossRatio >= 0.02 ? 64_000
            : 128_000;
    }

    private void ObserveRtt(uint rtt)
    {
        if (rtt == 0) return;
        if (rtt < _minimumRtt) _minimumRtt = rtt;
        if (rtt - _minimumRtt > Math.Max(RttInflationMicroseconds, _minimumRtt)) _windowDelayed = true;
    }
}
