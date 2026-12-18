namespace RelaxDesk.Mobile.Media.Input;

public enum PointerCaptureState
{
    Absolute = 0,
    Requested = 1,
    Captured = 2
}

/// <summary>
/// Manages optional session-only pointer capture transitions (P1).
/// Never enabled by default; always falls back cleanly to Absolute mode.
/// </summary>
public sealed class PointerCaptureStateMachine
{
    public const long RequestTimeoutMilliseconds = 1000;

    private long _requestStartMs;

    public PointerCaptureState State { get; private set; } = PointerCaptureState.Absolute;
    public bool IsCaptured => State == PointerCaptureState.Captured;

    public bool Request(long nowMs, bool supported, bool hasWindowFocus, bool canSendInput)
    {
        if (!supported || !hasWindowFocus || !canSendInput)
        {
            State = PointerCaptureState.Absolute;
            return false;
        }
        if (State == PointerCaptureState.Captured)
            return true;

        State = PointerCaptureState.Requested;
        _requestStartMs = nowMs;
        return true;
    }

    public bool CheckTimeout(long nowMs)
    {
        if (State != PointerCaptureState.Requested) return false;
        if (nowMs - _requestStartMs >= RequestTimeoutMilliseconds)
        {
            State = PointerCaptureState.Absolute;
            return true;
        }
        return false;
    }

    public void OnPlatformCaptureChanged(bool hasCapture)
    {
        State = hasCapture ? PointerCaptureState.Captured : PointerCaptureState.Absolute;
    }

    /// <summary>
    /// Exits capture (e.g. Ctrl+Alt+Home, touch exit button, focus loss, disconnect).
    /// Returns true if the platform view should also call ReleasePointerCapture().
    /// </summary>
    public bool Release()
    {
        bool needsPlatformRelease = State is PointerCaptureState.Requested or PointerCaptureState.Captured;
        State = PointerCaptureState.Absolute;
        return needsPlatformRelease;
    }
}
