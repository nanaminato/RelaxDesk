using System.Windows;
using System.Windows.Media;

namespace RelaxDesk.Viewer;

internal sealed class OfficeMotionCaptureFixture : FrameworkElement
{
    const int SequenceBits = 6;
    const double CellSize = 0.055, MarkerX = 0.08, MarkerY = 0.08, MarkerHeight = 0.10;
    readonly ImageSource officeScene = OfficeTextQuality.RenderReferenceBitmap();
    int sequence;

    public void ShowFrame(int number)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(number, 1 << SequenceBits);
        sequence = number;
        InvalidateVisual();
    }

    public Point[] ReadMarkerCenters() => Enumerable.Range(0, SequenceBits + 2)
        .Select(cell => PointToScreen(new Point(ActualWidth * (MarkerX + CellSize * (cell + 0.5)),
            ActualHeight * (MarkerY + MarkerHeight / 2)))).ToArray();

    protected override void OnRender(DrawingContext drawing)
    {
        double scroll = ActualHeight * (sequence * 0.018 % 1);
        drawing.DrawImage(officeScene, new Rect(0, -scroll, ActualWidth, ActualHeight));
        drawing.DrawImage(officeScene, new Rect(0, ActualHeight - scroll, ActualWidth, ActualHeight));
        for (int cell = 0; cell < SequenceBits + 2; cell++)
        {
            bool white = cell == 0 || (cell <= SequenceBits && (sequence & (1 << (cell - 1))) != 0);
            drawing.DrawRectangle(white ? Brushes.White : Brushes.Black, null,
                new Rect(ActualWidth * (MarkerX + CellSize * cell), ActualHeight * MarkerY,
                    ActualWidth * CellSize, ActualHeight * MarkerHeight));
        }
    }

    public static int ReadSequence(byte[] pixels, int width, (int X, int Y)[] centers)
    {
        int sequence = 0;
        for (int cell = 0; cell < centers.Length; cell++)
        {
            var (x, y) = centers[cell];
            int offset = (y * width + x) * 4;
            int light = (pixels[offset] + pixels[offset + 1] + pixels[offset + 2]) / 3;
            if (cell == 0 && light < 175 || cell == centers.Length - 1 && light > 75 || light is > 75 and < 175)
                return -1;
            if (light >= 175 && cell > 0 && cell < centers.Length - 1)
                sequence |= 1 << (cell - 1);
        }
        return sequence;
    }

}
