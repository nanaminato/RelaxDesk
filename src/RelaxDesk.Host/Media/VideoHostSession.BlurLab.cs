using RelaxDesk.Core.Media;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    // Only inspect the synthetic Annex B prefix, stopping at the first slice.
    // A recovery point is a diagnostic, never a substitute for SPS/PPS/IDR.
    private static void TraceAvcRefresh(long sequence, ReadOnlySpan<byte> data, bool key, bool forced,
        bool requested, long instance)
    {
        var (idr, independent, recovery) = VideoRefreshHeader.Inspect(data);
        if (key || forced || idr || recovery >= 0)
            Console.WriteLine($"lab_blur avc {sequence} bootstrap={(independent ? 1 : 0)} recovery={recovery} " +
                $"request={(requested ? 1 : 0)} instance={instance}");
    }
}
