using System.Runtime.InteropServices;

namespace RelaxDesk.Core.Audio;

// Compares sample rates in their own monotonic clock domains. The clocks do
// not need a shared epoch. Packet arrival times never enter the estimate.
public sealed class AudioDriftCorrector
{
    public const int ScratchBytes = (AudioProtocol.MaximumFrames + 24) * AudioProtocol.FrameBytes;
    private const double Nominal = AudioProtocol.Rate;
    private const double TicksPerSecond = 10_000_000;
    private const double MaximumDeviation = 0.002;
    private double _sourceRate = Nominal, _outputRate = Nominal;
    private long _sourceStart = -1, _sourceFrames, _lastSequence;
    private long _outputStart = -1;
    private double _outputStartFrames;
    private double _phase;

    public double CorrectionPpm => (_outputRate / _sourceRate - 1) * 1_000_000;
    private short _left, _right;

    public void Reset()
    {
        _sourceStart = _outputStart = -1;
        _sourceFrames = _lastSequence = 0;
        _sourceRate = _outputRate = Nominal;
        _phase = 0;
        _left = _right = 0;
    }

    public void ObserveOutput(double frames, long timestamp100Ns)
    {
        if (_outputStart < 0 || timestamp100Ns < _outputStart || frames < _outputStartFrames)
        {
            _outputStart = timestamp100Ns;
            _outputStartFrames = frames;
            _outputRate = Nominal;
            return;
        }
        long elapsed = timestamp100Ns - _outputStart;
        if (elapsed < 5 * TicksPerSecond) return;
        _outputRate = Smooth(_outputRate, (frames - _outputStartFrames) * TicksPerSecond / elapsed);
        _outputStart = timestamp100Ns;
        _outputStartFrames = frames;
    }

    private static double Smooth(double estimate, double measured) =>
        Math.Abs(measured / Nominal - 1) <= 0.003
            ? estimate + (Math.Clamp(measured, Nominal * (1 - MaximumDeviation), Nominal * (1 + MaximumDeviation)) - estimate) * 0.25
            : estimate;

    // Returns -1 when the caller can submit the original PCM without a copy.
    public int Correct(AudioFrame frame, Span<byte> scratch)
    {
        if (frame.Discontinuity) Reset();
        if (_sourceStart < 0 || frame.Sequence != _lastSequence + 1 || frame.Timestamp100Ns < _sourceStart)
        {
            _sourceStart = frame.Timestamp100Ns;
            _sourceFrames = 0;
        }
        long elapsed = frame.Timestamp100Ns - _sourceStart;
        if (elapsed >= 2 * TicksPerSecond)
        {
            _sourceRate = Smooth(_sourceRate, _sourceFrames * TicksPerSecond / elapsed);
            _sourceStart = frame.Timestamp100Ns;
            _sourceFrames = 0;
        }
        _sourceFrames += frame.Frames;
        _lastSequence = frame.Sequence;

        var input = MemoryMarshal.Cast<byte, short>(frame.Data);
        double step = _sourceRate / _outputRate;
        if (step == 1 && _phase == 0)
        {
            _left = input[^2];
            _right = input[^1];
            return -1;
        }

        var output = MemoryMarshal.Cast<byte, short>(scratch);
        int written = 0;
        while (_phase <= frame.Frames - 1)
        {
            int sample = (int)Math.Floor(_phase);
            double fraction = _phase - sample;
            int next = Math.Min(sample + 1, frame.Frames - 1) * AudioProtocol.Channels;
            short a = sample < 0 ? _left : input[sample * 2];
            short b = sample < 0 ? _right : input[sample * 2 + 1];
            output[written++] = (short)Math.Round(a + (input[next] - a) * fraction);
            output[written++] = (short)Math.Round(b + (input[next + 1] - b) * fraction);
            _phase += step;
        }
        _phase -= frame.Frames;
        _left = input[^2];
        _right = input[^1];
        return written * sizeof(short);
    }
}
