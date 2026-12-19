using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Viewer.Clipboard;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ClipboardLimitNoticeWindow? _clipboardLimitNotice;

    private void ShowClipboardPaste(ClipboardPasteProgress paste, bool sending, CancellationToken session)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!session.IsCancellationRequested && IsVisible)
                new ClipboardPasteWindow(this, paste, sending, session).Show();
        });
    }

    private void ShowClipboardFileLimitNotice(int actualCount, int limit, CancellationToken session)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (session.IsCancellationRequested || !IsVisible) return;
            _clipboardLimitNotice?.DismissSmoothly();
            var notice = new ClipboardLimitNoticeWindow(this, actualCount, limit);
            _clipboardLimitNotice = notice;
            notice.Closed += (_, _) =>
            {
                if (ReferenceEquals(_clipboardLimitNotice, notice))
                    _clipboardLimitNotice = null;
            };
            notice.Show();
        });
    }
}
