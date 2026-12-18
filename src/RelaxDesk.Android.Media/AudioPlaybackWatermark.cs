namespace RelaxDesk.Mobile.Media;

public enum AudioBacklogAction
{
    Play = 0,
    DropFrame = 1,
    FlushAndPlay = 2
}

/// <summary>
/// Controls AudioTrack playback backlog to prevent permanently pinned high audio latency.
/// Tolerates normal jitter and initial prefill; smoothly drains sustained high watermarks
/// and flushes severe stalls back to low latency.
/// </summary>
public sealed class AudioPlaybackWatermark
{
    public const double DefaultTargetMs = 40.0;
    public const double DefaultHighWatermarkMs = 75.0;
    public const double DefaultHardFlushMs = 150.0;
    public const int DefaultSustainedHighFrames = 4;

    private readonly double _targetMs;
    private readonly double _highWatermarkMs;
    private readonly double _hardFlushMs;
    private readonly int _sustainedHighFrames;

    private int _consecutiveHighFrames;
    private bool _draining;
    private bool _dropToggle;

    public int DroppedFrames { get; private set; }
    public int HardFlushes { get; private set; }

    public AudioPlaybackWatermark(
        double targetMs = DefaultTargetMs,
        double highWatermarkMs = DefaultHighWatermarkMs,
        double hardFlushMs = DefaultHardFlushMs,
        int sustainedHighFrames = DefaultSustainedHighFrames)
    {
        _targetMs = targetMs;
        _highWatermarkMs = highWatermarkMs;
        _hardFlushMs = hardFlushMs;
        _sustainedHighFrames = Math.Max(1, sustainedHighFrames);
    }

    public void Reset()
    {
        _consecutiveHighFrames = 0;
        _draining = false;
        _dropToggle = false;
    }

    /// <summary>
    /// Decides whether to play, drop, or hard-flush based on current AudioTrack queued milliseconds.
    /// <paramref name="playbackStarted"/> must be true (playback head has advanced > 0) before any
    /// backlog trimming occurs so initial prefill is never disrupted.
    /// </summary>
    public AudioBacklogAction Evaluate(double queuedMs, bool playbackStarted)
    {
        if (!playbackStarted || !double.IsFinite(queuedMs) || queuedMs < 0)
        {
            _consecutiveHighFrames = 0;
            _draining = false;
            return AudioBacklogAction.Play;
        }

        if (queuedMs >= _hardFlushMs)
        {
            Reset();
            HardFlushes++;
            return AudioBacklogAction.FlushAndPlay;
        }

        if (_draining)
        {
            if (queuedMs <= _targetMs)
            {
                _draining = false;
                _consecutiveHighFrames = 0;
                _dropToggle = false;
                return AudioBacklogAction.Play;
            }

            // Drop alternating frames to catch up smoothly without long silence gaps
            _dropToggle = !_dropToggle;
            if (_dropToggle)
            {
                DroppedFrames++;
                return AudioBacklogAction.DropFrame;
            }
            return AudioBacklogAction.Play;
        }

        if (queuedMs >= _highWatermarkMs)
        {
            _consecutiveHighFrames++;
            if (_consecutiveHighFrames >= _sustainedHighFrames)
            {
                _draining = true;
                _dropToggle = true;
                DroppedFrames++;
                return AudioBacklogAction.DropFrame;
            }
        }
        else
        {
            _consecutiveHighFrames = 0;
        }

        return AudioBacklogAction.Play;
    }
}
