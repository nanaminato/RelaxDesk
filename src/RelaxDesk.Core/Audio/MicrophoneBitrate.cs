namespace RelaxDesk.Core;

/// <summary>Adjusts voice bitrate after sustained changes in control RTT or the microphone send queue.</summary>
public sealed class MicrophoneBitrate
{
    const int ReducedBitrate = 20_000, CongestedBitrate = 16_000;
    int high, low, backlog;
    public int Current { get; private set; } = MicrophoneProtocol.DefaultBitrate;

    public int Observe(double roundTripMilliseconds, bool senderBacklog = false)
    {
        bool validRtt = double.IsFinite(roundTripMilliseconds) && roundTripMilliseconds >= 0;
        if (!validRtt && !senderBacklog) return Current;
        high = senderBacklog || roundTripMilliseconds >= 240 ? high + 1 : 0;
        backlog = senderBacklog ? backlog + 1 : 0;
        low = !senderBacklog && roundTripMilliseconds <= 120 ? low + 1 : 0;
        if (backlog >= 3 && Current == ReducedBitrate)
        {
            Current = CongestedBitrate;
            backlog = 0;
        }
        else if (high >= 3 && Current == MicrophoneProtocol.DefaultBitrate)
        {
            Current = ReducedBitrate;
            backlog = 0;
        }
        high = Math.Min(high, 3);
        backlog = Math.Min(backlog, 3);
        if (low >= 8)
        {
            Current = Current == CongestedBitrate ? ReducedBitrate : MicrophoneProtocol.DefaultBitrate;
            low = 0;
        }
        return Current;
    }
}
