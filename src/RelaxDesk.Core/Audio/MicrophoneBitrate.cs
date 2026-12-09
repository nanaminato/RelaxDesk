namespace RelaxDesk.Core.Audio;

/// <summary>Adjusts voice bitrate after sustained changes in control RTT or the microphone send queue.</summary>
public sealed class MicrophoneBitrate
{
    private const int ReducedBitrate = 20_000, CongestedBitrate = 16_000;
    private int _high, _low, _backlog;
    public int Current { get; private set; } = MicrophoneProtocol.DefaultBitrate;

    public int Observe(double roundTripMilliseconds, bool senderBacklog = false)
    {
        bool validRtt = double.IsFinite(roundTripMilliseconds) && roundTripMilliseconds >= 0;
        if (!validRtt && !senderBacklog) return Current;
        _high = senderBacklog || roundTripMilliseconds >= 240 ? _high + 1 : 0;
        _backlog = senderBacklog ? _backlog + 1 : 0;
        _low = !senderBacklog && roundTripMilliseconds <= 120 ? _low + 1 : 0;
        if (_backlog >= 3 && Current == ReducedBitrate)
        {
            Current = CongestedBitrate;
            _backlog = 0;
        }
        else if (_high >= 3 && Current == MicrophoneProtocol.DefaultBitrate)
        {
            Current = ReducedBitrate;
            _backlog = 0;
        }
        _high = Math.Min(_high, 3);
        _backlog = Math.Min(_backlog, 3);
        if (_low >= 8)
        {
            Current = Current == CongestedBitrate ? ReducedBitrate : MicrophoneProtocol.DefaultBitrate;
            _low = 0;
        }
        return Current;
    }
}
