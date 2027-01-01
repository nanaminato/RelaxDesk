using System.Runtime.InteropServices;
using Avalonia.Controls;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed class DesktopMicrophoneMonitor
{
    private Window? _window;
    private nint _micWindow;
    private uint _micSession;
    private ViewerMicrophone? _monitored;

    [DllImport("wtsapi32.dll")]
    private static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
    [DllImport("wtsapi32.dll")]
    private static extern bool WTSUnRegisterSessionNotification(nint hwnd);

    internal void Start(Window window, ViewerMicrophone microphone)
    {
        nint hwnd = window.TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0 || WindowsSessionAccess.Read().SessionId is not { } session ||
            session is 0 or uint.MaxValue || !WTSRegisterSessionNotification(hwnd, 0))
            throw new UnauthorizedAccessException("Cannot monitor Windows session");
        _window = window;
        _micWindow = hwnd;
        _micSession = session;
        _monitored = microphone;
        Win32Properties.AddWndProcHookCallback(window, OnMicrophoneMessage);
    }

    private nint OnMicrophoneMessage(nint hwnd, uint message, nint reason, nint session, ref bool handled)
    {
        if (hwnd == _micWindow && (message == 2 ||
            message == 0x2B1 && session.ToInt64() == _micSession &&
            (reason == 9 || SessionAgentProtocol.WindowsSessionEventRevokesLease(reason.ToInt64()))))
            _monitored?.Stop(desktopLost: true);
        return 0;
    }

    internal void Stop()
    {
        if (_micWindow == 0) return;
        Win32Properties.RemoveWndProcHookCallback(_window!, OnMicrophoneMessage);
        WTSUnRegisterSessionNotification(_micWindow);
        _micWindow = 0;
        _monitored = null;
        _window = null;
    }
}
