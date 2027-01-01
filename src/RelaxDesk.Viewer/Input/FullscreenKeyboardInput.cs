using RelaxDesk.Windows.Viewer;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Viewer.Input;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private const int LowLevelKeyboardHook = 13;
    private const uint ExtendedKey = 0x01;
    private const uint InjectedKey = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookData
    {
        public int VirtualKey;
        public uint ScanCode, Flags, Time;
        public nuint ExtraInfo;
    }

    private delegate nint KeyboardHookCallback(int code, nint message, nint data);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetKeyboardHook(int type, KeyboardHookCallback callback, nint module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static extern nint GetCurrentModule(string? moduleName);

    private KeyboardHookCallback? _fullscreenKeyboardCallback;
    private nint _fullscreenKeyboardHook;
    private nint _fullscreenKeyboardOwner;
    private readonly HashSet<(int Key, uint Scan, bool Extended)> _capturedKeys = [];
    private readonly HashSet<(int Key, uint Scan, bool Extended)> _forwardingKeys = [];

    private bool _fullscreenShortcutPending;

    private void InstallFullscreenKeyboard()
    {
        _fullscreenKeyboardOwner = new WindowInteropHelper(this).Handle;
        _fullscreenKeyboardCallback = RouteFullscreenKeyboard;
        _fullscreenKeyboardHook = SetKeyboardHook(LowLevelKeyboardHook, _fullscreenKeyboardCallback, GetCurrentModule(null), 0);
        if (_fullscreenKeyboardHook == 0)
            System.Diagnostics.Trace.TraceWarning("Fullscreen keyboard redirection unavailable (Win32 {0}).", Marshal.GetLastWin32Error());
    }

    private void RemoveFullscreenKeyboard()
    {
        if (_fullscreenKeyboardHook != 0) UnhookWindowsHookEx(_fullscreenKeyboardHook);
        _fullscreenKeyboardHook = 0;
        _fullscreenKeyboardCallback = null;
    }

    private bool RoutesWindowsShortcutsToRemote => RedirectWindowsShortcuts(_preferences.WindowsShortcuts, _fullScreen);

    private readonly HashSet<int> _windowsHandledKeys = [];

    private bool LetWindowsHandleKey(int key, nint flags, bool up) => LetWindowsHandleKey(key, flags, up, localWindow: false);

    private bool LetWindowsHandleKey(int key, nint flags, bool up, bool localWindow)
    {
        // Keep both halves of a press on the same desktop even if the
        // modifier is released first. WPF and the child HWND can see the same message.
        if (up || ((long)flags & (1L << 30)) != 0)
            return _windowsHandledKeys.Contains(key);

        bool local = (localWindow || !RoutesWindowsShortcutsToRemote) && RemoteKeyboardKeys.IsLocalWindowsShortcut(key, flags);
        if (local) _windowsHandledKeys.Add(key);
        else _windowsHandledKeys.Remove(key);
        return local;
    }

    private bool CanRedirectFullscreenKeyboard() =>
        RoutesWindowsShortcutsToRemote && !_fullscreenShortcutPending && IsActive && WindowState != WindowState.Minimized &&
        GetForegroundWindow() == _fullscreenKeyboardOwner &&
        _smoke is null && _inputAuthorized && _viewportInputReady &&
        _session is { IsCancellationRequested: false } &&
        (_displaySession is null || _displaySession.Ready) &&
        (_nativeView is { Visibility: Visibility.Visible } ? _nativeView.OwnsKeyboard : image.IsVisible && image.IsKeyboardFocusWithin);

    internal static bool RedirectWindowsShortcuts(WindowsShortcutMode mode, bool isFullScreen) =>
        mode == WindowsShortcutMode.Remote || mode == WindowsShortcutMode.FullScreenOnly && isFullScreen;

    private nint RouteFullscreenKeyboard(int code, nint message, nint data)
    {
        if (code == 0 && (int)message is 0x100 or 0x101 or 0x104 or 0x105)
        {
            var key = Marshal.PtrToStructure<KeyboardHookData>(data);
            if ((key.Flags & InjectedKey) == 0 && key.VirtualKey is > 0 and < 255 and not (0xE5 or 0xE7) &&
                RedirectFullscreenKey((int)message, key, CanRedirectFullscreenKeyboard()))
                return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    private bool RedirectFullscreenKey(int message, KeyboardHookData key, bool canRedirect)
    {
        bool up = message is 0x101 or 0x105;
        bool extended = (key.Flags & ExtendedKey) != 0;
        var identity = (key.VirtualKey, key.ScanCode, extended);
        bool captured = up ? _capturedKeys.Remove(identity) : _capturedKeys.Contains(identity);
        if (!captured)
        {
            // A key pressed locally before capture must also be released locally.
            if (up || !canRedirect || IsLocalKeyDown(key.VirtualKey)) return false;
            _capturedKeys.Add(identity);
            _forwardingKeys.Add(identity);
        }

        bool forward = up ? _forwardingKeys.Remove(identity) : _forwardingKeys.Contains(identity);
        // After focus changes, swallow the remainder of a captured key press
        // without replaying it into either desktop.
        if (!forward || _fullscreenShortcutPending) return true;
        if (!canRedirect)
        {
            ReleaseHeldInputs();
            return true;
        }

        nint flags = (nint)(1L | ((key.ScanCode & 255L) << 16) |
            (extended ? 1L << 24 : 0) | (captured ? 1L << 30 : 0));
        if (!up && !captured && _sessionToolbar is not null && IsConnectionShortcut(key.VirtualKey, CapturedModifiers()))
        {
            _fullscreenShortcutPending = true;
            var shortcutSession = _session;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                _fullscreenShortcutPending = false;
                if (_session == shortcutSession && CanRedirectFullscreenKeyboard() && _sessionToolbar is not null)
                    ExecuteConnectionShortcut(key.VirtualKey);
                else
                    ReleaseHeldInputs();
            });
            return true;
        }
        SendRawKey(key.VirtualKey, flags, up);
        return true;
    }

    private ModifierKeys CapturedModifiers()
    {
        var modifiers = ModifierKeys.None;
        foreach (var held in _forwardingKeys)
            modifiers |= held.Key switch
            {
                0x11 or 0xA2 or 0xA3 => ModifierKeys.Control,
                0x12 or 0xA4 or 0xA5 => ModifierKeys.Alt,
                0x10 or 0xA0 or 0xA1 => ModifierKeys.Shift,
                0x5B or 0x5C => ModifierKeys.Windows,
                _ => ModifierKeys.None
            };
        return modifiers;
    }
}
