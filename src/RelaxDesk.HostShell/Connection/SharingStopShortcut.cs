using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    internal const int StopSharingHotKeyId = 1;
    internal const int HotKeyMessage = 0x0312;
    // Alt, Control, Shift, and no key-repeat notifications.
    private const uint StopSharingModifiers = 0x4007;
    private const uint EscapeVirtualKey = 0x1B;
    private HwndSource? _shortcutSource;
    private bool _stopShortcutRegistered;

    private void ConfigureStopSharingShortcut()
    {
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is not HwndSource source) return;
            _shortcutSource = source;
            source.AddHook(HandleStopSharingShortcut);
            UpdateStopSharingShortcut();
        };
        Closed += (_, _) =>
        {
            ReleaseStopSharingShortcut();
            if (_shortcutSource is { IsDisposed: false } source)
                source.RemoveHook(HandleStopSharingShortcut);
            _shortcutSource = null;
        };
    }

    private void UpdateStopSharingShortcut()
    {
        if (_shortcutSource is not { IsDisposed: false } source) return;
        if (_sharingRequested || Host.Running || RestartPending)
        {
            if (!_stopShortcutRegistered)
                _stopShortcutRegistered = RegisterHotKey(source.Handle, StopSharingHotKeyId,
                    StopSharingModifiers, EscapeVirtualKey);
            start.ToolTip = _stopShortcutRegistered ? "Ctrl+Alt+Shift+Esc" : null;
        }
        else ReleaseStopSharingShortcut();
    }

    private void ReleaseStopSharingShortcut()
    {
        if (!_stopShortcutRegistered) return;
        if (_shortcutSource is { IsDisposed: false } source)
            UnregisterHotKey(source.Handle, StopSharingHotKeyId);
        _stopShortcutRegistered = false;
        start.ToolTip = null;
    }

    private nint HandleStopSharingShortcut(nint window, int message, nint keyId, nint modifiers, ref bool handled)
    {
        if (message != HotKeyMessage || keyId != StopSharingHotKeyId || !_stopShortcutRegistered) return 0;
        handled = true;
        _ = Dispatcher.InvokeAsync(StopSharing);
        return 0;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
