using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Viewer.Verification;

internal sealed class ProductionMotionSource : IDisposable
{
    private const int SequenceBits = OfficeMotionCaptureFixture.TargetSequenceBits;
    private readonly OfficeMotionCaptureFixture _fixture;
    private readonly long[] _requestedAt = new long[1 << SequenceBits];
    private readonly OfficeMotionClock _clock;
    private readonly Window _source;
    private readonly OfficeMotionDisplayState _displayState;
    private readonly byte[] _pixel = new byte[4];
    private DisplayBounds? _desktop;
    private (int X, int Y)[] _markers = [];
    private int _painted, _firstMatched, _lastMatched, _matched, _repeated, _beforeSource;

    public ProductionMotionSource(int framesPerSecond, bool integerScroll = false)
    {
        WindowsSessionAccess.EnsureAllowed();
        _fixture = new(SequenceBits, integerScroll, framesPerSecond: framesPerSecond);
        _source = _fixture.CreateWindow();
        _clock = new(_source.Dispatcher, Paint, framesPerSecond);
        _displayState = new(_source);
        _source.Closed += (_, _) => _clock.Stop();
    }

    public void Start()
    {
        _desktop = WindowsDisplays.Enumerate(false).Single(display => display.Primary).Bounds;
        Paint();
        _source.Show();
        _source.UpdateLayout();
        _markers = _fixture.ReadMarkerCenters()
            .Select(point => ((int)(point.X - _desktop.X), (int)(point.Y - _desktop.Y))).ToArray();
        if (_markers.Any(point => point.Item1 < 0 || point.Item1 >= _desktop.Width ||
            point.Item2 < 0 || point.Item2 >= _desktop.Height))
            throw new IOException("Motion fixture markers must fit on the Host's primary display");
        _clock.Start();
    }

    private void Paint()
    {
        int sequence = ++_painted;
        _requestedAt[sequence] = Stopwatch.GetTimestamp();
        _fixture.ShowFrame(sequence);
    }

    public long? Observe(DecodedMedia decoded, BitmapSource? bitmap)
    {
        if (_desktop is null || decoded.Frame.Width != _desktop.Width || decoded.Frame.Height != _desktop.Height)
            throw new IOException("The motion benchmark requires the Host's primary display at its physical resolution");
        int sequence = OfficeMotionCaptureFixture.ReadSequence(decoded.Pixels, decoded.Frame.Width, _markers);
        if (sequence <= 0 && _lastMatched == 0) { _beforeSource++; return null; }
        if (sequence == _lastMatched) { _repeated++; return null; }
        if (sequence < _lastMatched || sequence > _painted || bitmap is null)
            throw new IOException($"Unexpected desktop marker {sequence} after {_lastMatched}");
        OfficeMotionCaptureFixture.VerifyBitmap(bitmap, decoded.Pixels, decoded.Frame.Width, _markers, _pixel);
        if (_firstMatched == 0) _firstMatched = sequence;
        _lastMatched = sequence;
        _matched++;
        return _requestedAt[sequence];
    }

    public void Report()
    {
        _displayState.Report();
        int span = _lastMatched - _firstMatched;
        double paintFps = span > 0 ? span / Stopwatch.GetElapsedTime(_requestedAt[_firstMatched], _requestedAt[_lastMatched]).TotalSeconds : 0;
        int unobserved = _matched == 0 ? 0 : span + 1 - _matched;
        Console.WriteLine(FormattableString.Invariant(
            $"bitmap_motion_source marker_first={_firstMatched} marker_last={_lastMatched} paint_fps={paintFps:F2} matched={_matched} unobserved_markers={unobserved} repeated_submissions={_repeated} pre_marker_submissions={_beforeSource} paint_requests={_painted} render_calls={_fixture.RenderCalls}"));
    }

    public void Dispose()
    {
        _displayState.Dispose();
        if (_source.IsVisible) _source.Close();
        _clock.Dispose();
    }
}
