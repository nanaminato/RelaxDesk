using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using RelaxDesk.Viewer.Session;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    [StructLayout(LayoutKind.Sequential)] internal struct ScreenRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size; public ScreenRect Monitor, Work; public uint Flags;
    }
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint window, out ScreenRect rect);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    private Rect _fullscreenRestoreBounds;
    private ResizeMode _fullscreenRestoreResize;
    private WindowStyle _fullscreenRestoreStyle;
    private bool _applyingFullscreenBounds;
    private bool _changingFullscreen;
    private nint _fullscreenMonitor;

    private void InitializeFullscreenPresentation()
    {
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(FullscreenMessage);
        StateChanged += (_, _) =>
        {
            if (_changingFullscreen) return;
            if (_desktopView && !_fullScreen && WindowState == WindowState.Maximized)
            {
                ToggleFullScreen();
                return;
            }
            if (_fullScreen && WindowState != WindowState.Minimized)
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_fullScreen || WindowState == WindowState.Minimized) return;
                    if (WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;
                    ApplyFullscreenBounds();
                }, DispatcherPriority.Loaded);
        };
        DpiChanged += (_, _) => { if (_fullScreen) Dispatcher.BeginInvoke(ApplyFullscreenBounds, DispatcherPriority.Loaded); };
    }
    internal ScreenRect FullscreenMonitorBounds()
    {
        if (TryFullscreenMonitorBounds(out var bounds)) return bounds;
        throw new InvalidOperationException("The current display bounds are unavailable.");
    }

    private bool TryFullscreenMonitorBounds(out ScreenRect bounds)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        nint monitor = _fullScreen ? _fullscreenMonitor : 0;
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
        {
            monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
            if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            {
                bounds = default;
                return false;
            }
            if (_fullScreen) _fullscreenMonitor = monitor;
        }
        bounds = info.Monitor;
        return true;
    }

    private nint FullscreenMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (!_fullScreen) return 0;
        if (message == 0x007E) // WM_DISPLAYCHANGE
            Dispatcher.BeginInvoke(ApplyFullscreenBounds, DispatcherPriority.Loaded);
        if (message != 0x0024 || !TryFullscreenMonitorBounds(out var bounds)) return 0;
        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MaxPosition = new() { X = 0, Y = 0 };
        info.MaxSize = info.MaxTrack = new() { X = bounds.Right - bounds.Left, Y = bounds.Bottom - bounds.Top };
        Marshal.StructureToPtr(info, lParam, false); handled = true; return 0;
    }

    private void ApplyFullscreenBounds()
    {
        if (!_fullScreen || WindowState == WindowState.Minimized || _applyingFullscreenBounds) return;
        _applyingFullscreenBounds = true;
        try
        {
            if (!TryFullscreenMonitorBounds(out var bounds)) return;
            // Use the monitor rectangle, never the work area left by the taskbar.
            // Other local windows must remain accessible when viewer input is released.
            SetWindowPos(new WindowInteropHelper(this).Handle, 0, bounds.Left, bounds.Top,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x34);
        }
        finally { _applyingFullscreenBounds = false; }
    }

    private void SetFullScreenPresentation(bool enabled)
    {
        if (enabled == _fullScreen) return;
        _changingFullscreen = true;
        try
        {
            if (enabled)
            {
                _fullscreenMonitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
                // A session maximize is a full-screen request. Restore must return
                // to a decorated normal window, never maximize it again.
                _previousWindowState = WindowState.Normal;
                _fullscreenRestoreBounds = WindowState == WindowState.Normal ? new(Left, Top, Width, Height) : RestoreBounds;
                _fullscreenRestoreResize = ResizeMode; _fullscreenRestoreStyle = WindowStyle;
                _fullScreen = true;
                WindowState = WindowState.Normal; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized; ApplyFullscreenBounds();
            }
            else
            {
                _fullScreen = false; _fullscreenMonitor = 0; WindowState = WindowState.Normal;
                WindowStyle = _fullscreenRestoreStyle; ResizeMode = _fullscreenRestoreResize;
                Left = _fullscreenRestoreBounds.Left; Top = _fullscreenRestoreBounds.Top;
                Width = _fullscreenRestoreBounds.Width; Height = _fullscreenRestoreBounds.Height;
                WindowState = _previousWindowState;
            }
        }
        finally { _changingFullscreen = false; }
    }
}
