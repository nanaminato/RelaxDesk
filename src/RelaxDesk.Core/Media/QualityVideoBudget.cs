namespace RelaxDesk.Core.Media;

// Bound admitted encoded payload to the target plus a one-second burst.
public sealed class QualityVideoBudget(TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private long? _lastTimestamp;
    private int _previousBitrate;
    private double _availableBytes;

    public bool TryAdmit(int bytes, int bitrate)
    {
        long now = _clock.GetTimestamp();
        double capacity = bitrate / 8d;
        _availableBytes = _lastTimestamp is { } previous
            ? Math.Min(capacity, _availableBytes + _clock.GetElapsedTime(previous, now).TotalSeconds *
                Math.Min(_previousBitrate, bitrate) / 8d)
            : capacity;
        _lastTimestamp = now;
        _previousBitrate = bitrate;
        if (bytes > _availableBytes) return false;
        _availableBytes -= bytes;
        return true;
    }
}
