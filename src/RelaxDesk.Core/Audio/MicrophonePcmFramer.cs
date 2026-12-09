namespace RelaxDesk.Core.Audio;

public delegate void MicrophonePcmFrame(ReadOnlySpan<short> samples, long timestamp100Ns);

/// <summary>Formats shared-mode mono PCM as 20 ms codec calls without retaining old samples across capture gaps.</summary>
public sealed class MicrophonePcmFramer
{
    private readonly short[] _pending = new short[MicrophoneProtocol.SamplesPerFrame];
    private int _buffered;
    private long _timestamp;
    private bool _wasMuted;
    private double _previousGain;

    public double Append(ReadOnlySpan<short> input, long timestamp100Ns, bool discontinuity,
        double gain, bool muted, MicrophonePcmFrame send)
    {
        if (timestamp100Ns < 0 || !double.IsFinite(gain) || gain is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(gain));
        if (discontinuity || _wasMuted != muted || _previousGain != gain) Reset();
        if (_buffered != 0 && !input.IsEmpty)
        {
            // Some capture endpoints can jump without setting the discontinuity bit.
            // Allow ordinary timestamp jitter while rejecting a gap in a partial frame.
            if (HasTimestampGap(_timestamp, _buffered, timestamp100Ns)) Reset();
        }
        _wasMuted = muted;
        _previousGain = gain;
        double peak = 0;
        for (int offset = 0; offset < input.Length;)
        {
            if (_buffered == 0)
                _timestamp = checked(timestamp100Ns + (long)offset * 10_000_000 / MicrophoneProtocol.SampleRate);
            int count = Math.Min(_pending.Length - _buffered, input.Length - offset);
            for (int i = 0; i < count; i++)
            {
                short value = muted ? (short)0 : (short)Math.Round(input[offset + i] * gain);
                _pending[_buffered + i] = value;
                peak = Math.Max(peak, Math.Abs((int)value) / 32768d);
            }
            _buffered += count;
            offset += count;
            if (_buffered != _pending.Length) continue;
            _buffered = 0;
            try { send(_pending, _timestamp); }
            finally { Array.Clear(_pending); }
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
        Array.Clear(_pending);
        _buffered = 0;
    }
}
