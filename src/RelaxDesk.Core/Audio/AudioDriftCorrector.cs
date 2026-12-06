using System.Runtime.InteropServices;

namespace RelaxDesk.Core;

// Compares sample rates in their own monotonic clock domains. The clocks do
// not need a shared epoch. Packet arrival times never enter the estimate.
public sealed class AudioDriftCorrector
{
    public const int ScratchBytes = (AudioProtocol.MaximumFrames + 24) * AudioProtocol.FrameBytes;
    const double Nominal = AudioProtocol.Rate;
    const double TicksPerSecond = 10_000_000;
    const double MaximumDeviation = 0.002;
    double sourceRate = Nominal, outputRate = Nominal;
    long sourceStart = -1, sourceFrames, lastSequence;
    long outputStart = -1;
    double outputStartFrames;
    double phase;

    public double CorrectionPpm => (outputRate / sourceRate - 1) * 1_000_000;
    short left, right;

    public void Reset()
    {
        sourceStart = outputStart = -1;
        sourceFrames = lastSequence = 0;
        sourceRate = outputRate = Nominal;
        phase = 0;
        left = right = 0;
    }

    public void ObserveOutput(double frames, long timestamp100ns)
    {
        if (outputStart < 0 || timestamp100ns < outputStart || frames < outputStartFrames)
        {
            outputStart = timestamp100ns;
            outputStartFrames = frames;
            outputRate = Nominal;
            return;
        }
        long elapsed = timestamp100ns - outputStart;
        if (elapsed < 5 * TicksPerSecond) return;
        outputRate = Smooth(outputRate, (frames - outputStartFrames) * TicksPerSecond / elapsed);
        outputStart = timestamp100ns;
        outputStartFrames = frames;
    }

    static double Smooth(double estimate, double measured) =>
        Math.Abs(measured / Nominal - 1) <= 0.003
            ? estimate + (Math.Clamp(measured, Nominal * (1 - MaximumDeviation), Nominal * (1 + MaximumDeviation)) - estimate) * 0.25
            : estimate;

    // Returns -1 when the caller can submit the original PCM without a copy.
    public int Correct(AudioFrame frame, Span<byte> scratch)
    {
        if (frame.Discontinuity) Reset();
        if (sourceStart < 0 || frame.Sequence != lastSequence + 1 || frame.Timestamp100ns < sourceStart)
        {
            sourceStart = frame.Timestamp100ns;
            sourceFrames = 0;
        }
        long elapsed = frame.Timestamp100ns - sourceStart;
        if (elapsed >= 2 * TicksPerSecond)
        {
            sourceRate = Smooth(sourceRate, sourceFrames * TicksPerSecond / elapsed);
            sourceStart = frame.Timestamp100ns;
            sourceFrames = 0;
        }
        sourceFrames += frame.Frames;
        lastSequence = frame.Sequence;

        var input = MemoryMarshal.Cast<byte, short>(frame.Data);
        double step = sourceRate / outputRate;
        if (step == 1 && phase == 0)
        {
            left = input[^2];
            right = input[^1];
            return -1;
        }

        var output = MemoryMarshal.Cast<byte, short>(scratch);
        int written = 0;
        while (phase <= frame.Frames - 1)
        {
            int sample = (int)Math.Floor(phase);
            double fraction = phase - sample;
            int next = Math.Min(sample + 1, frame.Frames - 1) * AudioProtocol.Channels;
            short a = sample < 0 ? left : input[sample * 2];
            short b = sample < 0 ? right : input[sample * 2 + 1];
            output[written++] = (short)Math.Round(a + (input[next] - a) * fraction);
            output[written++] = (short)Math.Round(b + (input[next + 1] - b) * fraction);
            phase += step;
        }
        phase -= frame.Frames;
        left = input[^2];
        right = input[^1];
        return written * sizeof(short);
    }
}
