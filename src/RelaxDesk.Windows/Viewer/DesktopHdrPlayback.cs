using System.Diagnostics;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Viewer;

// Owned by the media thread. Rejection lasts until the next connection.
internal sealed class DesktopHdrPlayback(Action requestSdr, Func<nint, bool> hasHdrOutput)
{
    private bool _rejected;
    private long _lastCheck;
    private long? _pendingSince;
    internal bool Active { get; private set; }
    internal bool Pending => _pendingSince.HasValue;

    internal bool Accept(bool hdr, bool bitmap, bool keyFrame, ReadOnlySpan<byte> data)
    {
        if (hdr && _rejected) return false;
        Active = hdr;
        if (!hdr) _pendingSince = null;
        if (hdr && (bitmap || keyFrame && !HevcHdrFormat.IsMain10Pq(data)))
        {
            Reject();
            return false;
        }
        return true;
    }

    internal void Decoded(long now, bool produced)
    {
        if (Active && !produced) _pendingSince ??= now;
        else _pendingSince = null;
    }

    internal void CheckOutput(long now, nint hwnd)
    {
        if (!Active) return;
        if (_pendingSince is long start && Stopwatch.GetElapsedTime(start, now).TotalSeconds >= 2)
        {
            Reject();
            return;
        }
        if (Stopwatch.GetElapsedTime(_lastCheck, now).TotalSeconds < 1) return;
        _lastCheck = now;
        if (!hasHdrOutput(hwnd)) Reject();
    }

    internal void Reject()
    {
        if (_rejected) return;
        _rejected = true;
        Active = false;
        _pendingSince = null;
        requestSdr();
    }
}
