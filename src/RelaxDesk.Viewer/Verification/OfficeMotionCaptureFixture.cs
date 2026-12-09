using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Viewer.Rendering;

namespace RelaxDesk.Viewer.Verification;

internal sealed class OfficeMotionCaptureFixture(int sequenceBits = 6, bool integerScroll = false, bool inverseMarkerRow = false,
    int framesPerSecond = OfficeMotionClock.DefaultFrameRate) : FrameworkElement
{
    public const int TargetSequenceBits = 12;
    public const int TargetLastSequence = (1 << TargetSequenceBits) - 1;
    private const double CellSize = 0.055, MarkerX = 0.08, MarkerY = 0.08, MarkerHeight = 0.10;
    private readonly ImageSource _officeScene = OfficeTextQuality.RenderReferenceBitmap();
    private readonly double _scrollPerFrame = 0.018 * (OfficeMotionClock.DefaultFrameRate / (double)framesPerSecond);
    private int _sequence;

    public int RenderCalls { get; private set; }

    public void ShowFrame(int number)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(number, 1 << sequenceBits);
        _sequence = number;
        InvalidateVisual();
    }

    public Point[] ReadMarkerCenters() => Enumerable.Range(0, sequenceBits + 2)
        .Select(cell => PointToScreen(new Point(CellCenterX(ActualWidth, cell),
            ActualHeight * (MarkerY + MarkerHeight / 2)))).ToArray();

    public static (int X, int Y)[] TargetMarkerCenters(int width, int height, bool inverse) =>
        Enumerable.Range(0, TargetSequenceBits + 2)
            .Select(cell => ((int)CellCenterX(width, cell), (int)(height * (MarkerY + MarkerHeight * (inverse ? 0.75 : 0.25)))))
            .ToArray();

    private static double CellCenterX(double width, int cell) => width * (MarkerX + CellSize * (cell + 0.5));

    protected override void OnRender(DrawingContext drawing)
    {
        RenderCalls++;
        double scroll = ActualHeight * (_sequence * _scrollPerFrame % 1);
        if (integerScroll)
        {
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
            scroll = Math.Round(scroll * scale) / scale;
        }
        drawing.DrawImage(_officeScene, new Rect(0, -scroll, ActualWidth, ActualHeight));
        drawing.DrawImage(_officeScene, new Rect(0, ActualHeight - scroll, ActualWidth, ActualHeight));
        for (int cell = 0; cell < sequenceBits + 2; cell++)
        {
            bool white = IsWhite(_sequence, cell, sequenceBits);
            double x = ActualWidth * (MarkerX + CellSize * cell), y = ActualHeight * MarkerY;
            double height = ActualHeight * MarkerHeight;
            if (inverseMarkerRow) height /= 2;
            drawing.DrawRectangle(white ? Brushes.White : Brushes.Black, null,
                new Rect(x, y, ActualWidth * CellSize, height));
            if (inverseMarkerRow)
                drawing.DrawRectangle(white ? Brushes.Black : Brushes.White, null,
                    new Rect(x, y + height, ActualWidth * CellSize, height));
        }
    }

    private static bool IsWhite(int sequence, int cell, int bits) => cell == 0 || (cell <= bits && (sequence & (1 << (cell - 1))) != 0);

    public static int ReadSequence(byte[] pixels, int width, (int X, int Y)[] centers, bool inverse = false)
    {
        int sequence = 0;
        for (int cell = 0; cell < centers.Length; cell++)
        {
            var (x, y) = centers[cell];
            int offset = (y * width + x) * 4;
            int light = (pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3;
            if (inverse) light = 255 - light;
            if (cell == 0 && light < 175 || cell == centers.Length - 1 && light > 75 || light is > 75 and < 175)
                return -1;
            if (light >= 175 && cell > 0 && cell < centers.Length - 1)
                sequence |= 1 << (cell - 1);
        }
        return sequence;
    }

    public static void VerifyBitmap(BitmapSource bitmap, byte[] pixels, int width, (int X, int Y)[] centers, byte[] sample)
    {
        foreach (var (x, y) in centers)
        {
            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), sample, 4, 0);
            if (!sample.AsSpan(0, 3).SequenceEqual(pixels.AsSpan((y * width + x) * 4, 3)))
                throw new System.IO.IOException("Submitted bitmap differs from the decoded desktop marker");
        }
    }

    public Window CreateWindow(bool softwareComposition = false)
    {
        if (softwareComposition) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        return new Window
        {
            Title = "RelaxDesk motion capture verification",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Left = 0,
            Top = 0,
            Width = SystemParameters.PrimaryScreenWidth,
            Height = SystemParameters.PrimaryScreenHeight,
            ShowActivated = false,
            ShowInTaskbar = false,
            Topmost = true,
            Content = this
        };
    }
}
