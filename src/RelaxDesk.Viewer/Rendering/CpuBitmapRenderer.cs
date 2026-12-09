using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

public sealed class CpuBitmapRenderer(Image image)
{
    private readonly BitmapFrameBuffer _buffers = new(PixelFormats.Bgr32);
    private DecodedMedia? _retained;
    private byte[]? _composited;
    private bool _pointerVisible = true;
    private bool _syncedCursorActive;
    private RemoteCursorMode _syncedMode = RemoteCursorMode.Default;
    private Cursor? _syncedShapeCursor;

    internal RemoteCursorMode SyncedModeForTest => _syncedMode;
    internal Cursor? ActiveWpfCursorForTest => image.Cursor;

    public void SetPointerVisible(bool visible)
    {
        if (_pointerVisible == visible) return;
        _pointerVisible = visible;
        if (_syncedCursorActive)
        {
            RefreshSyncedCursor();
            return;
        }
        if (_retained is not null) Submit(_retained);
    }

    internal void SetSyncedCursor(bool active, RemoteCursorMode mode = RemoteCursorMode.Default, Cursor? shapeCursor = null)
    {
        bool wasActive = _syncedCursorActive;
        _syncedCursorActive = active;
        _syncedMode = active ? mode : RemoteCursorMode.Default;
        _syncedShapeCursor = active && mode == RemoteCursorMode.Shape ? shapeCursor : null;
        if (active)
        {
            RefreshSyncedCursor();
            if (!wasActive && _retained is not null && _composited is not null)
            {
                _composited = null;
                Submit(_retained);
            }
        }
        else if (wasActive)
        {
            image.ClearValue(FrameworkElement.CursorProperty);
            if (_retained is not null) Submit(_retained);
        }
    }

    private void RefreshSyncedCursor()
    {
        var desired = !_pointerVisible ? Cursors.Arrow : _syncedMode switch
        {
            RemoteCursorMode.Shape => _syncedShapeCursor ?? Cursors.Arrow,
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

    internal bool IsRetaining(DecodedMedia frame) => ReferenceEquals(_retained, frame);

    private void Retain(DecodedMedia frame)
    {
        if (IsRetaining(frame)) return;
        _retained?.Dispose();
        _retained = frame;
    }

    public double Submit(DecodedMedia frame) => Submit(frame, out _);

    internal double Submit(DecodedMedia frame, out double bitmapLockMs)
    {
        long started = Stopwatch.GetTimestamp();
        Retain(frame);
        byte[] pixels = frame.Pixels;
        if (_syncedCursorActive)
        {
            if (frame.Metadata.PointerType == CaptureMetadata.HostManagedPointer && _syncedMode != RemoteCursorMode.HostManaged)
                _syncedMode = RemoteCursorMode.HostManaged;
            RefreshSyncedCursor();
        }
        else
        {
            if (_pointerVisible && frame.Metadata.PointerVisible && frame.Metadata.PointerShape.Length != 0)
            {
                if (_composited?.Length != pixels.Length) _composited = new byte[pixels.Length];
                pixels.CopyTo(_composited, 0); pixels = _composited;
                PointerCompositor.Apply(pixels, frame.Frame.Width, frame.Frame.Height, frame.Metadata);
            }
            var cursor = _pointerVisible && frame.Metadata.UsesHostPointer ? Cursors.None : Cursors.Arrow;
            if (image.Cursor != cursor) image.Cursor = cursor;
        }
        var target = _buffers.Write(pixels, frame.Frame.Width, frame.Frame.Height, out bitmapLockMs);
        if (!ReferenceEquals(image.Source, target)) image.Source = target;
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    public void Clear()
    {
        if (_syncedCursorActive) RefreshSyncedCursor();
        else image.ClearValue(FrameworkElement.CursorProperty);
        image.Source = null;
        _buffers.Clear();
        _retained?.Dispose();
        _retained = null;
        _composited = null;
    }
}
