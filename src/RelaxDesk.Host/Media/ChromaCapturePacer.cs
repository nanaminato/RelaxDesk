using System.Diagnostics;

namespace RelaxDesk.Host;

// Overlap preparing a new independent frame with the tail of the current TCP write.
internal sealed class ChromaCapturePacer
{
    static readonly long SendOverlapMargin = Stopwatch.Frequency * 8 / 1000;
    static readonly long MaximumDelay = Stopwatch.Frequency / 10;
    static readonly long PollInterval = Stopwatch.Frequency / 200;
    long preparationTicks, captureNotBefore;
    double sendTicksPerByte;

    public void Prepared(long elapsedTicks)
    {
        long previous = preparationTicks;
        Volatile.Write(ref preparationTicks, previous == 0 ? elapsedTicks : (3 * previous + elapsedTicks) / 4);
    }

    public void BeginSend(int bytes)
    {
        double estimate = bytes * sendTicksPerByte;
        long delay = (long)Math.Clamp(estimate - Volatile.Read(ref preparationTicks) - SendOverlapMargin, 0, MaximumDelay);
        Volatile.Write(ref captureNotBefore, Stopwatch.GetTimestamp() + delay);
    }

    public void RecordSend(int bytes, long elapsedTicks)
    {
        double sample = (double)elapsedTicks / bytes;
        sendTicksPerByte = sendTicksPerByte == 0 ? sample : (3 * sendTicksPerByte + sample) / 4;
    }

    public void EndSend() => Volatile.Write(ref captureNotBefore, 0);

    public TimeSpan Delay()
    {
        long now = Stopwatch.GetTimestamp();
        long remaining = Math.Clamp(Volatile.Read(ref captureNotBefore) - now, 0, PollInterval);
        return Stopwatch.GetElapsedTime(now, now + remaining);
    }
}
