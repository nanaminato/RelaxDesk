namespace RelaxDesk.Core.Media;

// Experimental stop rule for a pair of cached, predicted outputs. The producer
// must ensure the capture is still idle and no recovery or hybrid work is due.
public static class StaticRefinementBudget
{
    public static bool CanStop(MediaCodec codec, bool hardware, int width, int height,
        int fps, int bitrate, int firstBytes, int secondBytes, long sinceRecoveryMs = long.MaxValue)
    {
        // Recent refresh requests or producer drops make output size a poor
        // indication of what was received. Preserve the original repeat limit.
        if (sinceRecoveryMs < 1000 || !hardware || codec is not (MediaCodec.H264 or MediaCodec.Hevc) ||
            width <= 0 || height <= 0 || fps is < 5 or > 144 || bitrate <= 0 ||
            firstBytes <= 0 || secondBytes <= 0) return false;

        // At least 0.25 target bits per pixel per frame and half a nominal
        // frame already spent on the two repeats. Tiny skips are inconclusive.
        return 4d * bitrate >= (double)width * height * fps &&
            ((long)firstBytes + secondBytes) * 16 * fps >= bitrate;
    }
}
