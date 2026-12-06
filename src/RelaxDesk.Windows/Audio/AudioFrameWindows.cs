namespace RelaxDesk.Windows;

// All stages use the Host's PCM timestamps. Aggregate records with matching
// session, stage and window, including fragments emitted after reattachment.
internal sealed class AudioFrameWindows(string stage, Action<string> log)
{
    public const long WindowTicks = 100_000_000;
    const long TicksPerSecond = 10_000_000;
    const int SampleRate = RelaxDesk.Core.AudioProtocol.Rate;
    long window = -1;
    int frames;

    public void Advance(long timestamp)
    {
        if (timestamp / WindowTicks > window) Flush();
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
            if (window != nextWindow)
            {
                Flush();
                window = nextWindow;
            }
            int chunk = Math.Min(count, windowFrames - (int)(sample % windowFrames));
            frames += chunk;
            count -= chunk;
            sample += chunk;
        }
    }

    public void Flush()
    {
        if (frames == 0) return;
        log($"audio_frames stage={stage} source_window_start_100ns={window * WindowTicks} window_seconds=10 frames={frames}");
        frames = 0;
    }
}

// A write attempt is attributed to the window of its first PCM frame.
internal sealed class AudioWriteWindows(Action<string> log)
{
    long window = -1;
    long totalUs, maxUs;
    int attempts, failed, over20ms, over50ms;

    public void Add(long timestamp, TimeSpan elapsed, bool completed)
    {
        long nextWindow = timestamp / AudioFrameWindows.WindowTicks;
        if (nextWindow != window)
        {
            Flush();
            window = nextWindow;
        }
        long microseconds = elapsed.Ticks / 10;
        attempts++;
        if (!completed) failed++;
        if (microseconds >= 20_000) over20ms++;
        if (microseconds >= 50_000) over50ms++;
        totalUs += microseconds;
        maxUs = Math.Max(maxUs, microseconds);
    }

    public void Flush()
    {
        if (attempts == 0) return;
        log($"audio_write source_window_start_100ns={window * AudioFrameWindows.WindowTicks} window_seconds=10 attempts={attempts} failed={failed} total_us={totalUs} max_us={maxUs} writes_ge_20ms={over20ms} writes_ge_50ms={over50ms}");
        totalUs = maxUs = 0;
        attempts = failed = over20ms = over50ms = 0;
    }
}
