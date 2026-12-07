using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal sealed class ProductionMotionSource : IDisposable
{
    const int SequenceBits = OfficeMotionCaptureFixture.TargetSequenceBits;
    readonly OfficeMotionCaptureFixture fixture;
    readonly long[] requestedAt = new long[1 << SequenceBits];
    readonly OfficeMotionClock clock;
    readonly Window source;
    readonly OfficeMotionDisplayState displayState;
    readonly byte[] pixel = new byte[4];
    DisplayBounds? desktop;
    (int X, int Y)[] markers = [];
    int painted, firstMatched, lastMatched, matched, repeated, beforeSource;

    public ProductionMotionSource(int framesPerSecond, bool integerScroll = false)
    {
        WindowsSessionAccess.EnsureAllowed();
        fixture = new(SequenceBits, integerScroll, framesPerSecond: framesPerSecond);
        source = fixture.CreateWindow();
        clock = new(source.Dispatcher, Paint, framesPerSecond);
        displayState = new(source);
        source.Closed += (_, _) => clock.Stop();
    }

    public void Start()
    {
        desktop = WindowsDisplays.Enumerate(false).Single(display => display.Primary).Bounds;
        Paint();
        source.Show();
        source.UpdateLayout();
        markers = fixture.ReadMarkerCenters()
            .Select(point => ((int)(point.X - desktop.X), (int)(point.Y - desktop.Y))).ToArray();
        if (markers.Any(point => point.Item1 < 0 || point.Item1 >= desktop.Width ||
            point.Item2 < 0 || point.Item2 >= desktop.Height))
            throw new IOException("Motion fixture markers must fit on the Host's primary display");
        clock.Start();
    }

    void Paint()
    {
        int sequence = ++painted;
        requestedAt[sequence] = Stopwatch.GetTimestamp();
        fixture.ShowFrame(sequence);
    }

    public long? Observe(DecodedMedia decoded, BitmapSource? bitmap)
    {
        if (desktop is null || decoded.Frame.Width != desktop.Width || decoded.Frame.Height != desktop.Height)
            throw new IOException("The motion benchmark requires the Host's primary display at its physical resolution");
        int sequence = OfficeMotionCaptureFixture.ReadSequence(decoded.Pixels, decoded.Frame.Width, markers);
        if (sequence <= 0 && lastMatched == 0) { beforeSource++; return null; }
        if (sequence == lastMatched) { repeated++; return null; }
        if (sequence < lastMatched || sequence > painted || bitmap is null)
            throw new IOException($"Unexpected desktop marker {sequence} after {lastMatched}");
        OfficeMotionCaptureFixture.VerifyBitmap(bitmap, decoded.Pixels, decoded.Frame.Width, markers, pixel);
        if (firstMatched == 0) firstMatched = sequence;
        lastMatched = sequence;
        matched++;
        return requestedAt[sequence];
    }

    public void Report()
    {
        displayState.Report();
        int span = lastMatched - firstMatched;
        double paintFps = span > 0 ? span / Stopwatch.GetElapsedTime(requestedAt[firstMatched], requestedAt[lastMatched]).TotalSeconds : 0;
        int unobserved = matched == 0 ? 0 : span + 1 - matched;
        Console.WriteLine(FormattableString.Invariant(
            $"bitmap_motion_source marker_first={firstMatched} marker_last={lastMatched} paint_fps={paintFps:F2} matched={matched} unobserved_markers={unobserved} repeated_submissions={repeated} pre_marker_submissions={beforeSource} paint_requests={painted} render_calls={fixture.RenderCalls}"));
    }

    public void Dispose()
    {
        displayState.Dispose();
        if (source.IsVisible) source.Close();
        clock.Dispose();
    }
}
