using System.IO;
using System.Windows.Media.Imaging;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal sealed class RemoteMotionProbe(bool allowUnreadablePredictedMarkers = false)
{
    readonly byte[] sample = new byte[4];
    (int X, int Y)[]? markers, inverseMarkers;
    int first, last, matched, repeated, missing, beforeTarget, unreadablePredicted, consecutiveUnreadable;

    public bool Observe(DecodedMedia decoded, BitmapSource? bitmap)
    {
        int width = decoded.Frame.Width, height = decoded.Frame.Height;
        markers ??= OfficeMotionCaptureFixture.TargetMarkerCenters(width, height, inverse: false);
        inverseMarkers ??= OfficeMotionCaptureFixture.TargetMarkerCenters(width, height, inverse: true);
        int sequence = OfficeMotionCaptureFixture.ReadSequence(decoded.Pixels, width, markers);
        if (sequence <= 0 || sequence != OfficeMotionCaptureFixture.ReadSequence(decoded.Pixels, width, inverseMarkers, inverse: true))
        {
            if (first != 0)
            {
                if (allowUnreadablePredictedMarkers && !decoded.Frame.KeyFrame && ++consecutiveUnreadable <= 3)
                {
                    unreadablePredicted++;
                    return false;
                }
                throw new IOException("The remote office motion target was obscured or moved during the probe");
            }
            beforeTarget++;
            return false;
        }
        consecutiveUnreadable = 0;
        if (sequence == last)
        {
            repeated++;
            return false;
        }
        if (bitmap is null) throw new IOException("Missing submitted bitmap for the remote office motion marker");
        OfficeMotionCaptureFixture.VerifyBitmap(bitmap, decoded.Pixels, width, markers, sample);
        OfficeMotionCaptureFixture.VerifyBitmap(bitmap, decoded.Pixels, width, inverseMarkers, sample);

        if (first == 0) first = sequence;
        else
        {
            int period = OfficeMotionCaptureFixture.TargetLastSequence;
            int advance = (sequence - last + period) % period;
            if (advance > period / 2) throw new IOException("The remote office motion marker moved backwards");
            missing += advance - 1;
        }
        last = sequence;
        matched++;
        return true;
    }

    public void Report()
    {
        Console.WriteLine($"bitmap_remote_motion marker_first={first} marker_last={last} matched={matched} unobserved_markers={missing} repeated_submissions={repeated} pre_marker_submissions={beforeTarget}");
        if (allowUnreadablePredictedMarkers)
            Console.WriteLine($"bitmap_remote_motion_chroma unreadable_predicted_markers={unreadablePredicted}");
    }
}
