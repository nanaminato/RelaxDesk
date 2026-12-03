namespace RelaxDesk.Core;

public delegate void MicrophonePcmFrame(ReadOnlySpan<short> samples, long timestamp100ns);

/// <summary>Formats shared-mode mono PCM as 20 ms codec calls without retaining old samples across capture gaps.</summary>
public sealed class MicrophonePcmFramer
{
    readonly short[] pending = new short[MicrophoneProtocol.SamplesPerFrame];
    int buffered;
    long timestamp;
    bool wasMuted;
    double previousGain;

    public double Append(ReadOnlySpan<short> input, long timestamp100ns, bool discontinuity,
        double gain, bool muted, MicrophonePcmFrame send)
    {
        if (timestamp100ns < 0 || !double.IsFinite(gain) || gain is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(gain));
        if (discontinuity || wasMuted != muted || previousGain != gain) Reset();
        if (buffered != 0 && !input.IsEmpty)
        {
            // Some capture endpoints can jump without setting the discontinuity bit.
            // Allow ordinary timestamp jitter while rejecting a gap in a partial frame.
            if (HasTimestampGap(timestamp, buffered, timestamp100ns)) Reset();
        }
        wasMuted = muted;
        previousGain = gain;
        double peak = 0;
        for (int offset = 0; offset < input.Length;)
        {
            if (buffered == 0)
                timestamp = checked(timestamp100ns + (long)offset * 10_000_000 / MicrophoneProtocol.SampleRate);
            int count = Math.Min(pending.Length - buffered, input.Length - offset);
            for (int i = 0; i < count; i++)
            {
                short value = muted ? (short)0 : (short)Math.Round(input[offset + i] * gain);
                pending[buffered + i] = value;
                peak = Math.Max(peak, Math.Abs((int)value) / 32768d);
            }
            buffered += count;
            offset += count;
            if (buffered != pending.Length) continue;
            buffered = 0;
            try { send(pending, timestamp); }
            finally { Array.Clear(pending); }
        }
        return peak;
    }

    internal static bool HasTimestampGap(long previousTimestamp, int previousSamples, long nextTimestamp)
    {
        long expected = (long)previousSamples * TimeSpan.TicksPerSecond / MicrophoneProtocol.SampleRate;
        long actual = nextTimestamp - previousTimestamp;
        const long tolerance = 5 * TimeSpan.TicksPerMillisecond;
        return actual < expected - tolerance || actual > expected + tolerance;
    }

    public void Reset()
    {
        Array.Clear(pending);
        buffered = 0;
    }
}
