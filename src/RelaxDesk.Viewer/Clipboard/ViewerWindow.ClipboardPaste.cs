using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Viewer.Clipboard;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private void ShowClipboardPaste(ClipboardPasteProgress paste, bool sending, CancellationToken session)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!session.IsCancellationRequested && IsVisible)
                new ClipboardPasteWindow(this, paste, sending, session).Show();
        });
    }
}
