using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelaxDesk.Viewer.Devices;

// The image's native dimensions must not affect the card's layout.
public sealed class DevicePreview : Grid
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (!double.IsFinite(availableSize.Width)) return base.MeasureOverride(availableSize);
        var size = new Size(availableSize.Width, availableSize.Width * 9 / 16);
        base.MeasureOverride(size);
        return size;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        var bounds = new Rect(info.NewSize);
        // Extend below the preview so only the two top corners are rounded.
        var rounded = new RectangleGeometry(new Rect(0, 0, bounds.Width, bounds.Height + 7), 7, 7);
        Clip = new CombinedGeometry(GeometryCombineMode.Intersect, rounded, new RectangleGeometry(bounds));
    }
}
