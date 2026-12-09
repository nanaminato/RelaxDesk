using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;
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
