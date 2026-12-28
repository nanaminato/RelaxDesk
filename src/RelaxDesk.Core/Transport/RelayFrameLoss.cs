namespace RelaxDesk.Core.Transport;

// Datagram packet loss can be small even when most multi-fragment pictures
// cannot be reassembled. Count actual incomplete assemblies, not skipped
// sequence numbers (the producer may itself drop frames).
internal sealed class RelayFrameLoss
{
    private long? _start;
    private long _discarded;
    private int _delivered;
    private bool _previousSevere;

    // Called on successful delivery only, by the single reader of one Relay
    // candidate. A quiet desktop does not advance this policy.
    internal bool Observe(TimeProvider clock, long now, long discarded)
    {
        var elapsed = _start.HasValue ? clock.GetElapsedTime(_start.Value, now) : TimeSpan.MaxValue;
        if (elapsed > TimeSpan.FromSeconds(2) || discarded < _discarded)
        {
            _start = now;
            _discarded = discarded;
            _delivered = 0;
            _previousSevere = false;
            return false;
        }

        ++_delivered;
        if (elapsed < TimeSpan.FromSeconds(1)) return false;
        long lost = discarded - _discarded;
        // Two consecutive windows, at least three retirements per window
        // and at least one third of observed frames incomplete in each.
        bool severe = lost >= 3 && lost * 2 >= _delivered;
        bool fallback = severe && _previousSevere;
        _previousSevere = severe;
        _start = now;
        _discarded = discarded;
        _delivered = 0;
        return fallback;
    }
}
