using RelaxDesk.Core.Input;

namespace RelaxDesk.Mobile.Media;

// UI-thread state for one binding. Only coalesce repeated informational
// notices. A separate rejected or partially sent input always gets a result.
public sealed class TextInjectionNotices(long initialSequence)
{
    private long _sequence = initialSequence;
    private string? _last;
    private long _shownAt;

    public bool ResultUnknown => _last == TextInjectionProtocol.StatusUnknown;

    public bool Accept(long sequence, long sent, string status, long now)
    {
        if (sequence <= _sequence || sequence > sent) return false;
        _sequence = sequence;
        // A worker may only acknowledge forwarding. Keep that information in
        // the input menu without interrupting typing or cancelling a failure.
        if (status == TextInjectionProtocol.StatusUnknown)
        {
            _last = status;
            return false;
        }
        if (status == _last && now - _shownAt < 500 && status == TextInjectionProtocol.StatusUnicodeFallback)
            return false;
        _last = status;
        _shownAt = now;
        return true;
    }
}
