namespace RelaxDesk.Core.Transfers;

// Payload bytes per second. The user limit is independently enforced by
// FileTransferClient, including during recovery from congestion.
public sealed class FileLinkBudget
{
    long initial, current, lastBytes, lastDrops;
    double bestRtt = double.PositiveInfinity;
    int healthy;

    public long Reset(long startingRate)
    {
        initial = current = startingRate;
        healthy = 0;
        lastBytes = lastDrops = 0;
        bestRtt = double.PositiveInfinity;
        return current;
    }

    public long Observe(double rttMs, long videoDrops, long transferred)
    {
        if (initial == 0 || !double.IsFinite(rttMs) || rttMs <= 0) return current;
        bool active = transferred > lastBytes;
        bool loss = videoDrops > lastDrops && lastBytes != 0;
        lastBytes = transferred;
        lastDrops = videoDrops;
        bestRtt = Math.Min(bestRtt, rttMs);
        if (!active)
        {
            current = initial;
            healthy = 0;
        }
        else if (loss || rttMs > Math.Min(180, bestRtt * 2 + 40))
        {
            current = Math.Max(Math.Min(initial, 128 * 1024), current / 2);
            healthy = 0;
        }
        else if (rttMs <= Math.Min(80, bestRtt + 20))
        {
            if (++healthy >= 2)
            {
                current = Math.Min(Math.Min(initial * 16, FileTransferClient.MaximumRateBytesPerSecond), current * 2);
                healthy = 0;
            }
        }
        else healthy = 0;
        return current;
    }
}
