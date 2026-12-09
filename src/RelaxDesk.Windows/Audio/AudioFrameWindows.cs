using RelaxDesk.Core.Audio;

namespace RelaxDesk.Windows.Audio;

// All stages use the Host's PCM timestamps. Aggregate records with matching
// session, stage and window, including fragments emitted after reattachment.
internal sealed class AudioFrameWindows(string stage, Action<string> log)
{
    public const long WindowTicks = 100_000_000;
    private const long TicksPerSecond = 10_000_000;
    private const int SampleRate = AudioProtocol.Rate;
    private long _window = -1;
    private int _frames;

    public void Advance(long timestamp)
    {
        if (timestamp / WindowTicks > _window) Flush();
    }

    public void Add(long timestamp, int frameOffset, int count)
    {
        long sample = timestamp / TicksPerSecond * SampleRate +
            (timestamp % TicksPerSecond * SampleRate + TicksPerSecond / 2) / TicksPerSecond +
            frameOffset;
        const int windowFrames = SampleRate * 10;
        while (count > 0)
        {
            long nextWindow = sample / windowFrames;
            if (_window != nextWindow)
            {
                Flush();
                _window = nextWindow;
            }
            int chunk = Math.Min(count, windowFrames - (int)(sample % windowFrames));
            _frames += chunk;
            count -= chunk;
            sample += chunk;
        }
    }

    public void Flush()
    {
        if (_frames == 0) return;
        log($"audio_frames stage={stage} source_window_start_100ns={_window * WindowTicks} window_seconds=10 frames={_frames}");
        _frames = 0;
    }
}

// A write attempt is attributed to the window of its first PCM frame.
internal sealed class AudioWriteWindows(Action<string> log)
{
    private long _window = -1;
    private long _totalUs, _maxUs;
    private int _attempts, _failed, _over20Ms, _over50Ms;

    public void Add(long timestamp, TimeSpan elapsed, bool completed)
    {
        long nextWindow = timestamp / AudioFrameWindows.WindowTicks;
        if (nextWindow != _window)
        {
            Flush();
            _window = nextWindow;
        }
        long microseconds = elapsed.Ticks / 10;
        _attempts++;
        if (!completed) _failed++;
        if (microseconds >= 20_000) _over20Ms++;
        if (microseconds >= 50_000) _over50Ms++;
        _totalUs += microseconds;
        _maxUs = Math.Max(_maxUs, microseconds);
    }

    public void Flush()
    {
        if (_attempts == 0) return;
        log($"audio_write source_window_start_100ns={_window * AudioFrameWindows.WindowTicks} window_seconds=10 attempts={_attempts} failed={_failed} total_us={_totalUs} max_us={_maxUs} writes_ge_20ms={_over20Ms} writes_ge_50ms={_over50Ms}");
        _totalUs = _maxUs = 0;
        _attempts = _failed = _over20Ms = _over50Ms = 0;
    }
}
