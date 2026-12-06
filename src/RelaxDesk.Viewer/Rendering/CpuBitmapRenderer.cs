using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using RelaxDesk.Core;
using RelaxDesk.Windows;
namespace RelaxDesk.Viewer;

public sealed class CpuBitmapRenderer(Image image)
{
    readonly BitmapFrameBuffer buffers = new(PixelFormats.Bgr32);
    DecodedMedia? retained;
    byte[]? composited;
    bool pointerVisible = true;
    bool syncedCursorActive;
    RemoteCursorMode syncedMode = RemoteCursorMode.Default;
    Cursor? syncedShapeCursor;

    internal RemoteCursorMode SyncedModeForTest => syncedMode;
    internal Cursor? ActiveWpfCursorForTest => image.Cursor;

    public void SetPointerVisible(bool visible)
    {
        if (pointerVisible == visible) return;
        pointerVisible = visible;
        if (syncedCursorActive)
        {
            RefreshSyncedCursor();
            return;
        }
        if (retained is not null) Submit(retained);
    }

    internal void SetSyncedCursor(bool active, RemoteCursorMode mode = RemoteCursorMode.Default, Cursor? shapeCursor = null)
    {
        bool wasActive = syncedCursorActive;
        syncedCursorActive = active;
        syncedMode = active ? mode : RemoteCursorMode.Default;
        syncedShapeCursor = active && mode == RemoteCursorMode.Shape ? shapeCursor : null;
        if (active)
        {
            RefreshSyncedCursor();
            if (!wasActive && retained is not null && composited is not null)
            {
                composited = null;
                Submit(retained);
            }
        }
        else if (wasActive)
        {
            image.ClearValue(FrameworkElement.CursorProperty);
            if (retained is not null) Submit(retained);
        }
    }

    void RefreshSyncedCursor()
    {
        var desired = !pointerVisible ? Cursors.Arrow : syncedMode switch
        {
            RemoteCursorMode.Shape => syncedShapeCursor ?? Cursors.Arrow,
            RemoteCursorMode.Hidden or RemoteCursorMode.HostManaged => Cursors.None,
            _ => Cursors.Arrow
        };
        if (!ReferenceEquals(image.Cursor, desired))
        {
            image.Cursor = desired;
            if (image.IsVisible && image.IsMouseOver)
                Mouse.UpdateCursor();
        }
    }

    internal bool IsRetaining(DecodedMedia frame) => ReferenceEquals(retained, frame);

    void Retain(DecodedMedia frame)
    {
        if (IsRetaining(frame)) return;
        retained?.Dispose();
        retained = frame;
    }

    public double Submit(DecodedMedia frame) => Submit(frame, out _);

    internal double Submit(DecodedMedia frame, out double bitmapLockMs)
    {
        long started = Stopwatch.GetTimestamp();
        Retain(frame);
        byte[] pixels = frame.Pixels;
        if (syncedCursorActive)
        {
            if (frame.Metadata.PointerType == CaptureMetadata.HostManagedPointer && syncedMode != RemoteCursorMode.HostManaged)
                syncedMode = RemoteCursorMode.HostManaged;
            RefreshSyncedCursor();
        }
        else
        {
            if (pointerVisible && frame.Metadata.PointerVisible && frame.Metadata.PointerShape.Length != 0)
            {
                if (composited?.Length != pixels.Length) composited = new byte[pixels.Length];
                pixels.CopyTo(composited, 0); pixels = composited;
                PointerCompositor.Apply(pixels, frame.Frame.Width, frame.Frame.Height, frame.Metadata);
            }
            var cursor = pointerVisible && frame.Metadata.UsesHostPointer ? Cursors.None : Cursors.Arrow;
            if (image.Cursor != cursor) image.Cursor = cursor;
        }
        var target = buffers.Write(pixels, frame.Frame.Width, frame.Frame.Height, out bitmapLockMs);
        if (!ReferenceEquals(image.Source, target)) image.Source = target;
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    public void Clear()
    {
        if (syncedCursorActive) RefreshSyncedCursor();
        else image.ClearValue(FrameworkElement.CursorProperty);
        image.Source = null;
        buffers.Clear();
        retained?.Dispose();
        retained = null;
        composited = null;
    }
}
