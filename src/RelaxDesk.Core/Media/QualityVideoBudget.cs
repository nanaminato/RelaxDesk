namespace RelaxDesk.Core;

// Bound admitted encoded payload to the target plus a one-second burst.
public sealed class QualityVideoBudget(TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    long? lastTimestamp;
    int previousBitrate;
    double availableBytes;

    public bool TryAdmit(int bytes, int bitrate)
    {
        long now = clock.GetTimestamp();
        double capacity = bitrate / 8d;
        availableBytes = lastTimestamp is { } previous
            ? Math.Min(capacity, availableBytes + clock.GetElapsedTime(previous, now).TotalSeconds *
                Math.Min(previousBitrate, bitrate) / 8d)
            : capacity;
        lastTimestamp = now;
        previousBitrate = bitrate;
        if (bytes > availableBytes) return false;
        availableBytes -= bytes;
        return true;
    }
}
