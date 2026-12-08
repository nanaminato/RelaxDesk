using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    [StructLayout(LayoutKind.Sequential)] internal struct ScreenRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
    }
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo
    {
        public uint Size; public ScreenRect Monitor, Work; public uint Flags;
    }
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint window, out ScreenRect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    Rect fullscreenRestoreBounds;
    ResizeMode fullscreenRestoreResize;
    WindowStyle fullscreenRestoreStyle;
    bool applyingFullscreenBounds;
    bool changingFullscreen;
    nint fullscreenMonitor;

    void InitializeFullscreenPresentation()
    {
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(FullscreenMessage);
        StateChanged += (_, _) =>
        {
            if (changingFullscreen) return;
            if (desktopView && !fullScreen && WindowState == WindowState.Maximized)
            {
                ToggleFullScreen();
                return;
            }
            if (fullScreen && WindowState != WindowState.Minimized)
                Dispatcher.BeginInvoke(() =>
                {
                    if (!fullScreen || WindowState == WindowState.Minimized) return;
                    if (WindowState != WindowState.Maximized) WindowState = WindowState.Maximized;
                    ApplyFullscreenBounds();
                }, DispatcherPriority.Loaded);
        };
        DpiChanged += (_, _) => { if (fullScreen) Dispatcher.BeginInvoke(ApplyFullscreenBounds, DispatcherPriority.Loaded); };
    }
    internal ScreenRect FullscreenMonitorBounds()
    {
        if (TryFullscreenMonitorBounds(out var bounds)) return bounds;
        throw new InvalidOperationException("The current display bounds are unavailable.");
    }
    bool TryFullscreenMonitorBounds(out ScreenRect bounds)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        nint monitor = fullScreen ? fullscreenMonitor : 0;
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
        {
            monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
            if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            {
                bounds = default;
                return false;
            }
            if (fullScreen) fullscreenMonitor = monitor;
        }
        bounds = info.Monitor;
        return true;
    }
    nint FullscreenMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (!fullScreen) return 0;
        if (message == 0x007E) // WM_DISPLAYCHANGE
            Dispatcher.BeginInvoke(ApplyFullscreenBounds, DispatcherPriority.Loaded);
        if (message != 0x0024 || !TryFullscreenMonitorBounds(out var bounds)) return 0;
        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MaxPosition = new() { X = 0, Y = 0 };
        info.MaxSize = info.MaxTrack = new() { X = bounds.Right - bounds.Left, Y = bounds.Bottom - bounds.Top };
        Marshal.StructureToPtr(info, lParam, false); handled = true; return 0;
    }
    void ApplyFullscreenBounds()
    {
        if (!fullScreen || WindowState == WindowState.Minimized || applyingFullscreenBounds) return;
        applyingFullscreenBounds = true;
        try
        {
            if (!TryFullscreenMonitorBounds(out var bounds)) return;
            // Use the monitor rectangle, never the work area left by the taskbar.
            // Other local windows must remain accessible when viewer input is released.
            SetWindowPos(new WindowInteropHelper(this).Handle, 0, bounds.Left, bounds.Top,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x34);
        }
        finally { applyingFullscreenBounds = false; }
    }
    void SetFullScreenPresentation(bool enabled)
    {
        if (enabled == fullScreen) return;
        changingFullscreen = true;
        try
        {
            if (enabled)
            {
                fullscreenMonitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);
                // A session maximize is a full-screen request. Restore must return
                // to a decorated normal window, never maximize it again.
                previousWindowState = WindowState.Normal;
                fullscreenRestoreBounds = WindowState == WindowState.Normal ? new(Left, Top, Width, Height) : RestoreBounds;
                fullscreenRestoreResize = ResizeMode; fullscreenRestoreStyle = WindowStyle;
                fullScreen = true;
                WindowState = WindowState.Normal; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized; ApplyFullscreenBounds();
            }
            else
            {
                fullScreen = false; fullscreenMonitor = 0; WindowState = WindowState.Normal;
                WindowStyle = fullscreenRestoreStyle; ResizeMode = fullscreenRestoreResize;
                Left = fullscreenRestoreBounds.Left; Top = fullscreenRestoreBounds.Top;
                Width = fullscreenRestoreBounds.Width; Height = fullscreenRestoreBounds.Height;
                WindowState = previousWindowState;
            }
        }
        finally { changingFullscreen = false; }
    }
}
