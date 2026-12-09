using System.IO;
using System.Windows.Media.Imaging;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Verification;

internal sealed class RemoteMotionProbe(bool allowUnreadablePredictedMarkers = false)
{
    private readonly byte[] _sample = new byte[4];
    private (int X, int Y)[]? _markers, _inverseMarkers;
    private int _first, _last, _matched, _repeated, _missing, _beforeTarget, _unreadablePredicted, _consecutiveUnreadable;

    public bool Observe(DecodedMedia decoded, BitmapSource? bitmap)
    {
        int width = decoded.Frame.Width, height = decoded.Frame.Height;
        _markers ??= OfficeMotionCaptureFixture.TargetMarkerCenters(width, height, inverse: false);
        _inverseMarkers ??= OfficeMotionCaptureFixture.TargetMarkerCenters(width, height, inverse: true);
        int sequence = OfficeMotionCaptureFixture.ReadSequence(decoded.Pixels, width, _markers);
        if (sequence <= 0 || sequence != OfficeMotionCaptureFixture.ReadSequence(decoded.Pixels, width, _inverseMarkers, inverse: true))
        {
            if (_first != 0)
            {
                if (allowUnreadablePredictedMarkers && !decoded.Frame.KeyFrame && ++_consecutiveUnreadable <= 3)
                {
                    _unreadablePredicted++;
                    return false;
                }
                throw new IOException("The remote office motion target was obscured or moved during the probe");
            }
            _beforeTarget++;
            return false;
        }
        _consecutiveUnreadable = 0;
        if (sequence == _last)
        {
            _repeated++;
            return false;
        }
        if (bitmap is null) throw new IOException("Missing submitted bitmap for the remote office motion marker");
        OfficeMotionCaptureFixture.VerifyBitmap(bitmap, decoded.Pixels, width, _markers, _sample);
        OfficeMotionCaptureFixture.VerifyBitmap(bitmap, decoded.Pixels, width, _inverseMarkers, _sample);

        if (_first == 0) _first = sequence;
        else
        {
            int period = OfficeMotionCaptureFixture.TargetLastSequence;
            int advance = (sequence - _last + period) % period;
            if (advance > period / 2) throw new IOException("The remote office motion marker moved backwards");
            _missing += advance - 1;
        }
        _last = sequence;
        _matched++;
        return true;
    }

    public void Report()
    {
        Console.WriteLine($"bitmap_remote_motion marker_first={_first} marker_last={_last} matched={_matched} unobserved_markers={_missing} repeated_submissions={_repeated} pre_marker_submissions={_beforeTarget}");
        if (allowUnreadablePredictedMarkers)
            Console.WriteLine($"bitmap_remote_motion_chroma unreadable_predicted_markers={_unreadablePredicted}");
    }
}
