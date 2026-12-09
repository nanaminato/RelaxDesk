namespace RelaxDesk.Windows.Session;

// An explicitly armed local transition can preserve the session while video
// and input are paused. It grants no access to the non-Default desktop.
public sealed class DesktopElevationPause(TimeProvider? clock = null)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private readonly object _sync = new();
    private readonly TimeProvider _time = clock ?? TimeProvider.System;
    private TaskCompletionSource? _parked;
    private bool _autoParked;
    private uint _origin;
    private bool _startedOnPhysicalConsole;
    private long _started;

    public bool IsPaused { get { lock (_sync) return _parked is not null; } }

    public Task Begin(WindowsSessionSnapshot current)
    {
        current.EnsureAllowed();
        lock (_sync)
        {
            if (_parked is not null) throw new InvalidOperationException("Desktop elevation already pending");
            _origin = current.SessionId!.Value;
            _startedOnPhysicalConsole = current.ConsoleSessionId == _origin;
            _started = _time.GetTimestamp();
            _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _parked.Task;
        }
    }

    public void CaptureParked()
    {
        lock (_sync) _parked?.TrySetResult();
    }

    public void Check(WindowsSessionSnapshot current)
    {
        lock (_sync)
        {
            if (_parked is null) { current.EnsureAllowed(); return; }
            RequireSameSession(current);
            if (current.Denial is not (null or "input-desktop-unavailable" or "input-desktop-unsupported"))
                current.EnsureAllowed();
        }
    }

    /// <summary>
    /// Automatically parks capture/input when an unexpected secure desktop (UAC)
    /// appears in ordinary-user mode and resumes once the Default desktop returns,
    /// keeping the remote session connected.
    /// </summary>
    public void CheckOrAutoPause(WindowsSessionSnapshot current)
    {
        lock (_sync)
        {
            if (_parked is null)
            {
                if (current.TemporaryInputDesktopUnavailable && current.SessionId is { } sid)
                {
                    _origin = sid;
                    _startedOnPhysicalConsole = current.ConsoleSessionId == sid;
                    _started = _time.GetTimestamp();
                    _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _autoParked = true;
                    return;
                }
                current.EnsureAllowed();
                return;
            }
            RequireSameSession(current);
            if (_autoParked && current.Denial is null)
            {
                _parked = null;
                _autoParked = false;
                return;
            }
            if (current.Denial is not (null or "input-desktop-unavailable" or "input-desktop-unsupported"))
                current.EnsureAllowed();
        }
    }

    public void Resume(WindowsSessionSnapshot current)
    {
        lock (_sync)
        {
            RequireSameSession(current);
            current.EnsureAllowed();
            if (_parked?.Task.IsCompletedSuccessfully != true)
                throw new InvalidOperationException("Capture must acknowledge the desktop pause");
            _parked = null;
        }
    }

    public async Task ResumeWhenAvailable(Func<WindowsSessionSnapshot> read, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var current = read();
            Check(current);
            if (current.Denial is null)
            {
                cancellation.ThrowIfCancellationRequested();
                Resume(current);
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), _time, cancellation);
        }
    }

    private void RequireSameSession(WindowsSessionSnapshot snapshot)
    {
        if (snapshot.SessionId is null)
            throw new WindowsSessionUnavailableException("session-query-failed");
        if (snapshot.SessionId != _origin || _startedOnPhysicalConsole && snapshot.ConsoleSessionId != _origin)
            throw new WindowsSessionUnavailableException("physical-console-session-changed");
        if (_time.GetElapsedTime(_started) >= Limit)
            throw new WindowsSessionUnavailableException("expected-desktop-transition-expired");
    }
}
