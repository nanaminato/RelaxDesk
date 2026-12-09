using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    static readonly TimeSpan LocalInputPauseDuration = TimeSpan.FromSeconds(60);
    LocalInputHooks? _localInputHooks;
    DispatcherTimer? _localInputPauseTimer;
    string? _localInputPauseSession;

    void ConfigureLocalInputPause()
    {
        PauseLocalInput.Click += PauseLocalInputClicked;
        Closed += (_, _) => EndLocalInputPause();
    }

    void PauseLocalInputClicked(object sender, RoutedEventArgs args)
    {
        string? sessionId = _displayedSessionId;
        if (!CanPauseLocalInput || sessionId is null) return;
        if (MessageBox.Show(this, Strings.Get("Host.LocalInputPauseConfirm"), Strings.Get("Host.LocalInputPause"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes ||
            _displayedSessionId != sessionId || !CanPauseLocalInput || !IsUnlockedInputDesktop()) return;

        var hooks = new LocalInputHooks(LocalInputPauseDuration,
            () =>
            {
                if (CanKeepLocalInputPaused)
                    LocalizedText.Bind(LocalInputPauseStatus, "Text", "Host.LocalInputPauseActive");
            },
            () =>
            {
                EndLocalInputPause();
                _ = StopSharing();
            });
        if (!hooks.TryStart())
        {
            hooks.Dispose();
            LocalizedText.Bind(LocalInputPauseStatus, "Text", "Host.LocalInputPauseFailed");
            return;
        }

        _localInputPauseSession = sessionId;
        _localInputHooks = hooks;
        _localInputPauseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _localInputPauseTimer.Tick += (_, _) =>
        {
            if (hooks.Expired || !CanKeepLocalInputPaused || !IsUnlockedInputDesktop())
                EndLocalInputPause();
        };
        _localInputPauseTimer.Start();
        LocalizedText.Bind(LocalInputPauseStatus, "Text", "Host.LocalInputPausePending");
        UpdateLocalInputPause();
    }

    bool CanKeepLocalInputPaused => Host.Running && _activeInput && !_stoppingSharing && !_closing && !_fullControlRequest &&
        _displayedSessionId is not null && _displayedSessionId == _localInputPauseSession;
    bool CanPauseLocalInput => _localInputHooks is null && Host.Running && _activeInput && !_stoppingSharing && !_closing &&
        !_fullControlRequest && _displayedSessionId is not null;

    static bool IsUnlockedInputDesktop()
    {
        try
        {
            var desktop = WindowsSessionAccess.Read();
            return desktop.Denial is null && desktop.Locked == false && desktop.SessionId == desktop.ConsoleSessionId;
        }
        catch (WindowsSessionUnavailableException) { return false; }
    }

    void UpdateLocalInputPause()
    {
        if (_localInputHooks is not null && !CanKeepLocalInputPaused) EndLocalInputPause();
        PauseLocalInput.IsEnabled = CanPauseLocalInput;
    }

    void EndLocalInputPause()
    {
        if (_localInputHooks is null) return;
        _localInputPauseTimer?.Stop();
        _localInputPauseTimer = null;
        _localInputHooks.Dispose();
        _localInputHooks = null;
        _localInputPauseSession = null;
        LocalInputPauseStatus.Text = "";
        PauseLocalInput.IsEnabled = CanPauseLocalInput;
    }
}

internal sealed class LocalInputHooks(TimeSpan duration, Action activated, Action stopSharing, TimeProvider? time = null) : IDisposable
{
    const int KeyboardHook = 13;
    const int MouseHook = 14;
    const int KeyDown = 0x0100;
    const int SystemKeyDown = 0x0104;
    const int F11 = 0x7A;
    const int F12 = 0x7B;
    readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    readonly TimeProvider _clock = time ?? TimeProvider.System;
    nint _keyboard, _mouse;
    HookProcedure? _keyboardProcedure, _mouseProcedure;
    long _started = (time ?? TimeProvider.System).GetTimestamp();
    bool _armed;
    bool _revoked;

    internal bool Expired => _revoked || _clock.GetElapsedTime(_started) >=
        (_armed ? duration : TimeSpan.FromSeconds(10));
    internal bool SuppressesPhysicalInput => _armed && !Expired;

    internal bool TryStart()
    {
        _started = _clock.GetTimestamp();
        _keyboardProcedure = FilterKeyboard;
        _mouseProcedure = FilterMouse;
        nint module = GetModuleHandle(null);
        _keyboard = SetWindowsHookEx(KeyboardHook, _keyboardProcedure, module, 0);
        if (_keyboard == 0) return false;
        _mouse = SetWindowsHookEx(MouseHook, _mouseProcedure, module, 0);
        return _mouse != 0;
    }

    nint FilterKeyboard(int code, nint message, nint data)
    {
        if (code != 0 || !SuppressKey(Marshal.ReadInt32(data),
                message == KeyDown || message == SystemKeyDown, (Marshal.ReadInt32(data, 8) & 0x10) != 0, OtherKeysHeld))
            return CallNextHookEx(0, code, message, data);
        return 1;
    }

    internal bool SuppressKey(int key, bool pressed, bool injected, Func<bool> otherKeysHeld)
    {
        if (Expired || injected) return false;
        if (!_armed)
        {
            if (!pressed || key != F11 || otherKeysHeld()) return false;
            _armed = true;
            _started = _clock.GetTimestamp();
            _ = _dispatcher.InvokeAsync(activated);
            return true;
        }
        if (pressed && key == F12)
        {
            _revoked = true;
            _ = _dispatcher.InvokeAsync(stopSharing, DispatcherPriority.Send);
        }
        return true;
    }

    nint FilterMouse(int code, nint message, nint data) =>
        code == 0 && SuppressesPhysicalInput && (Marshal.ReadInt32(data, 12) & 0x01) == 0
            ? 1 : CallNextHookEx(0, code, message, data);

    // Losing an up event for a key held before activation can leave the
    // foreground application with a stuck key or mouse button.
    static bool OtherKeysHeld()
    {
        for (int key = 1; key <= 254; key++)
            if (key != F11 && GetAsyncKeyState(key) < 0) return true;
        return false;
    }

    public void Dispose()
    {
        _revoked = true;
        if (_mouse != 0) UnhookWindowsHookEx(_mouse);
        if (_keyboard != 0) UnhookWindowsHookEx(_keyboard);
        _mouse = _keyboard = 0;
        GC.KeepAlive(_mouseProcedure);
        GC.KeepAlive(_keyboardProcedure);
    }

    delegate nint HookProcedure(int code, nint message, nint data);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    static extern nint GetModuleHandle(string? module);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    static extern nint SetWindowsHookEx(int hook, HookProcedure callback, nint module, uint thread);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);
}
