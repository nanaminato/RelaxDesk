using System.Diagnostics;

namespace RelaxDesk.Host.Media;

// Overlap preparing a new independent frame with the tail of the current TCP write.
internal sealed class ChromaCapturePacer
{
    private static readonly long SendOverlapMargin = Stopwatch.Frequency * 8 / 1000;
    private static readonly long MaximumDelay = Stopwatch.Frequency / 10;
    private static readonly long PollInterval = Stopwatch.Frequency / 200;
    private long _preparationTicks, _captureNotBefore;
    private double _sendTicksPerByte;

    public void Prepared(long elapsedTicks)
    {
        long previous = _preparationTicks;
        Volatile.Write(ref _preparationTicks, previous == 0 ? elapsedTicks : (3 * previous + elapsedTicks) / 4);
    }

    public void BeginSend(int bytes)
    {
        double estimate = bytes * _sendTicksPerByte;
        long delay = (long)Math.Clamp(estimate - Volatile.Read(ref _preparationTicks) - SendOverlapMargin, 0, MaximumDelay);
        Volatile.Write(ref _captureNotBefore, Stopwatch.GetTimestamp() + delay);
    }

    public void RecordSend(int bytes, long elapsedTicks)
    {
        double sample = (double)elapsedTicks / bytes;
        _sendTicksPerByte = _sendTicksPerByte == 0 ? sample : (3 * _sendTicksPerByte + sample) / 4;
    }

    public void EndSend() => Volatile.Write(ref _captureNotBefore, 0);

    public TimeSpan Delay()
    {
        long now = Stopwatch.GetTimestamp();
        long remaining = Math.Clamp(Volatile.Read(ref _captureNotBefore) - now, 0, PollInterval);
        return Stopwatch.GetElapsedTime(now, now + remaining);
    }
}
