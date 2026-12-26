using RelaxDesk.Core.Input;

namespace RelaxDesk.Mobile.Media;

// UI-thread state for one binding. Only coalesce repeated informational
// notices. A separate rejected or partially sent input always gets a result.
public sealed class TextInjectionNotices(long initialSequence)
{
    private long _sequence = initialSequence;
    private string? _last;
    private long _shownAt;

    public bool Accept(long sequence, long sent, string status, long now)
    {
        if (sequence <= _sequence || sequence > sent) return false;
        _sequence = sequence;
        if (status == _last && now - _shownAt < 500 &&
            status is TextInjectionProtocol.StatusUnicodeFallback or TextInjectionProtocol.StatusUnknown)
            return false;
        _last = status;
        _shownAt = now;
        return true;
    }
}
