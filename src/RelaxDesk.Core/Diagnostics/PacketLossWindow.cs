using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Diagnostics;

internal sealed class PacketLossWindow(TimeProvider clock)
{
    private readonly record struct Sample(long Time, ulong Sent, ulong Lost);
    private readonly List<Sample> _samples = new(16);
    private int _revision;

    public void Observe(int revision, QuicSendStatistics counters)
    {
        lock (_samples)
        {
            var current = new Sample(clock.GetTimestamp(), counters.SentPackets, counters.EstimatedLostPackets);
            if (_samples.Count > 0)
            {
                var last = _samples[^1];
                if (revision != _revision || current.Sent < last.Sent ||
                    clock.GetElapsedTime(last.Time, current.Time).TotalSeconds > 10)
                    _samples.Clear();
                else if (current.Time == last.Time)
                    _samples.RemoveAt(_samples.Count - 1);
            }
            _revision = revision;
            // Keep one sample before the boundary for interpolation. Bound extra probe traffic.
            while (_samples.Count >= 128 || _samples.Count >= 2 &&
                   clock.GetElapsedTime(_samples[1].Time, current.Time).TotalSeconds >= 10)
                _samples.RemoveAt(0);
            _samples.Add(current);
        }
    }

    public double? Read(int revision)
    {
        lock (_samples)
        {
            if (_revision != revision || _samples.Count < 2 ||
                clock.GetElapsedTime(_samples[^1].Time).TotalSeconds > 10) return null;
            var shortRate = Rate(3);
            var longRate = Rate(10);
            return shortRate.HasValue && longRate.HasValue ? Math.Max(shortRate.Value, longRate.Value) : shortRate ?? longRate;
        }
    }

    private double? Rate(int seconds)
    {
        Sample end = _samples[^1];
        double sent = 0, lost = 0;
        for (int i = _samples.Count - 1; i > 0; i--)
        {
            var newer = _samples[i];
            var older = _samples[i - 1];
            double remaining = seconds - clock.GetElapsedTime(newer.Time, end.Time).TotalSeconds;
            if (remaining <= 0) break;
            // Weight packet counts, not percentages, when a pong straddles the window.
            double fraction = Math.Min(1, remaining / clock.GetElapsedTime(older.Time, newer.Time).TotalSeconds);
            sent += (newer.Sent - older.Sent) * fraction;
            lost += newer.Lost >= older.Lost ? (newer.Lost - older.Lost) * fraction
                : -(double)(older.Lost - newer.Lost) * fraction;
        }
        return sent > 0 ? Math.Clamp(100 * lost / sent, 0, 100) : null;
    }
}
