using System.Windows.Input;
using System.Windows.Interop;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Rendering;

internal sealed class RemoteSystemCursor(CaptureMetadata pointer, double scaleX = 1, double scaleY = 1)
    : NativeSystemCursor(pointer, scaleX, scaleY)
{
    private Cursor? _wpfCursor;
    internal Cursor WpfCursor
    {
        get
        {
            ObjectDisposedException.ThrowIf(CursorHandle.IsClosed, this);
            return _wpfCursor ??= CursorInteropHelper.Create(CursorHandle);
        }
    }

    public override void Dispose()
    {
        _wpfCursor?.Dispose();
        _wpfCursor = null;
        base.Dispose();
    }
}
