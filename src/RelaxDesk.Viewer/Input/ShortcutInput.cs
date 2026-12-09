using RelaxDesk.Core.Input;
using RelaxDesk.Viewer.Input;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private void SendShortcut(RemoteShortcut shortcut)
    {
        if (_session is null || _session.IsCancellationRequested || !IsActive) return;
        // Flush any physical modifiers before a complete, balanced chord.
        // Queue overflow cancels the session; Host lifecycle releases its keys.
        ReleaseHeldInputs();
        foreach (var key in RemoteShortcuts.Create(shortcut)) Send(key.Code, key.Up);
        Dispatcher.BeginInvoke(() =>
        {
            if (_session is null || _session.IsCancellationRequested || !IsActive) return;
            if (_nativeView is { Visibility: System.Windows.Visibility.Visible }) _nativeView.FocusInput(); else image.Focus();
        });
    }
}
