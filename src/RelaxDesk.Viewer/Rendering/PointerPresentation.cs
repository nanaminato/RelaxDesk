using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    volatile bool remotePointerVisible;
    Action<bool>? pointerPresentationChanged;
    DispatcherTimer? pointerPresentationTimer;
    bool remotePointerSyncActive;
    string? cursorDiagnosticSessionId;
    RemotePointerUpdate currentPointerUpdate = new(RemoteCursorMode.Default);
    byte[] currentPointerRawShape = [];
    RemoteSystemCursor? activeRemoteCursor;
    (double ScaleX, double ScaleY) activeCursorScale = (1.0, 1.0);
    CpuBitmapRenderer? activeCpuRenderer;
    Action<RemotePointerUpdate>? pointerUpdateForVerification;
    internal (double ScaleX, double ScaleY)? CursorScaleOverrideForVerification;
    internal RemoteSystemCursor? ActiveRemoteCursorForTest => activeRemoteCursor;
    internal RemoteCursorMode CurrentSyncedCursorModeForTest => currentPointerUpdate.Mode;

    [StructLayout(LayoutKind.Sequential)] struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(CursorPoint point);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();

    void ConfigurePointerPresentation()
    {
        // WPF and the native video child do not share mouse tracking. In particular,
        // crossing into non-client areas or another HWND can leave the last hit stale.
        // Recheck while a remote pointer is shown, even when video and mouse messages stop.
        pointerPresentationTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        pointerPresentationTimer.Tick += (_, _) => RefreshPointerPresentation();
        Closed += (_, _) => { pointerPresentationTimer.Stop(); EndRemotePointerSync(); };
        MouseMove += (_, _) => RefreshPointerPresentation();
        MouseLeave += (_, _) => SetPointerPresentation(false);
        Activated += (_, _) => RefreshPointerPresentation();
        Deactivated += (_, _) => SetPointerPresentation(false);
        DpiChanged += (_, _) => RefreshRemoteCursorDpi();
        image.MouseEnter += (_, _) => RefreshPointerPresentation();
        image.MouseLeave += (_, _) => SetPointerPresentation(false);
    }

    void BeginRemotePointerSync(bool active, CpuBitmapRenderer cpu, string? diagnosticSessionId = null)
    {
        EndRemotePointerSync();
        activeCpuRenderer = cpu;
        remotePointerSyncActive = active;
        cursorDiagnosticSessionId = diagnosticSessionId;
        ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "presentation",
            detail: active ? "path=control_sync" : "path=legacy_video_metadata");
        currentPointerUpdate = new(RemoteCursorMode.Default);
        currentPointerRawShape = [];
        activeCursorScale = ResolveRemoteCursorScale();
        if (active)
        {
            nativeView?.SetSyncedCursor(true, RemoteCursorMode.Default);
            cpu.SetSyncedCursor(true, RemoteCursorMode.Default);
        }
    }

    void EndRemotePointerSync()
    {
        var previous = activeRemoteCursor;
        activeRemoteCursor = null;
        currentPointerUpdate = new(RemoteCursorMode.Default);
        currentPointerRawShape = [];
        remotePointerSyncActive = false;
        cursorDiagnosticSessionId = null;
        nativeView?.SetSyncedCursor(false);
        activeCpuRenderer?.SetSyncedCursor(false);
        activeCpuRenderer = null;
        previous?.Dispose();
    }

    internal void ResetSyncedPointerToDefault()
    {
        if (!remotePointerSyncActive) return;
        ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "fallback", currentPointerUpdate,
            "reason=display_reset effective_mode=Default");
        ApplySyncedPointerOnUi(new(RemoteCursorMode.Default, DisplayGeneration: displaySession?.Generation ?? 0), []);
    }

    (double ScaleX, double ScaleY) ResolveRemoteCursorScale()
    {
        if (CursorScaleOverrideForVerification is { } overridden)
            return overridden;
        var localDpi = VisualTreeHelper.GetDpi(this);
        double localX = localDpi.PixelsPerInchX > 0 ? localDpi.PixelsPerInchX : 96.0;
        double localY = localDpi.PixelsPerInchY > 0 ? localDpi.PixelsPerInchY : 96.0;
        double remoteX = 96.0, remoteY = 96.0;
        if (displaySession?.Snapshot is { Unavailable: false, Displays.Length: > 0 } state)
        {
            var selected = state.Selected == "all"
                ? state.Displays.FirstOrDefault(d => d.Primary) ?? state.Displays[0]
                : state.Displays.FirstOrDefault(d => string.Equals(d.Id, state.Selected, StringComparison.OrdinalIgnoreCase))
                  ?? state.Displays.FirstOrDefault(d => d.Primary) ?? state.Displays[0];
            if (selected.DpiX > 0) remoteX = selected.DpiX;
            if (selected.DpiY > 0) remoteY = selected.DpiY;
        }
        return (Math.Clamp(localX / remoteX, 0.25, 4.0), Math.Clamp(localY / remoteY, 0.25, 4.0));
    }

    internal void RefreshRemoteCursorDpi()
    {
        if (!remotePointerSyncActive) return;
        var nextScale = ResolveRemoteCursorScale();
        if (Math.Abs(nextScale.ScaleX - activeCursorScale.ScaleX) < 0.01 &&
            Math.Abs(nextScale.ScaleY - activeCursorScale.ScaleY) < 0.01)
            return;
        activeCursorScale = nextScale;
        if (currentPointerUpdate.Mode == RemoteCursorMode.Shape && currentPointerRawShape.Length != 0)
            RebuildSyncedShapeCursor(currentPointerUpdate, currentPointerRawShape, forceRebuild: true);
    }

    internal void ApplySyncedPointerOnUi(RemotePointerUpdate update, byte[] rawShape)
    {
        if (!remotePointerSyncActive) return;
        if (displaySession is not null)
        {
            if (update.DisplayGeneration != 0 && update.DisplayGeneration < displaySession.Generation)
            {
                ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "ignore", update, "reason=stale_display");
                return;
            }
            if (displaySession.Snapshot.Unavailable && update.Mode != RemoteCursorMode.Default)
            {
                ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "fallback", update,
                    "reason=display_unavailable effective_mode=Default");
                update = new(RemoteCursorMode.Default, DisplayGeneration: displaySession.Generation);
                rawShape = [];
            }
        }

        if (update.Mode == RemoteCursorMode.Shape && rawShape.Length != 0)
        {
            RebuildSyncedShapeCursor(update, rawShape, forceRebuild: false);
            return;
        }

        var previous = activeRemoteCursor;
        activeRemoteCursor = null;
        currentPointerUpdate = update;
        currentPointerRawShape = [];
        var effectiveMode = update.Mode is RemoteCursorMode.Hidden or RemoteCursorMode.HostManaged
            ? update.Mode
            : RemoteCursorMode.Default;
        nativeView?.SetSyncedCursor(true, effectiveMode);
        activeCpuRenderer?.SetSyncedCursor(true, effectiveMode);
        ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "apply", update, $"effective_mode={effectiveMode}");
        previous?.Dispose();
    }

    void RebuildSyncedShapeCursor(RemotePointerUpdate update, byte[] rawShape, bool forceRebuild)
    {
        var scale = ResolveRemoteCursorScale();
        if (!forceRebuild &&
            activeRemoteCursor is not null &&
            currentPointerUpdate.Mode == RemoteCursorMode.Shape &&
            currentPointerUpdate.PointerType == update.PointerType &&
            currentPointerUpdate.Width == update.Width &&
            currentPointerUpdate.Height == update.Height &&
            currentPointerUpdate.Pitch == update.Pitch &&
            currentPointerUpdate.HotspotX == update.HotspotX &&
            currentPointerUpdate.HotspotY == update.HotspotY &&
            Math.Abs(scale.ScaleX - activeCursorScale.ScaleX) < 0.01 &&
            Math.Abs(scale.ScaleY - activeCursorScale.ScaleY) < 0.01 &&
            currentPointerRawShape.AsSpan().SequenceEqual(rawShape))
        {
            currentPointerUpdate = update;
            nativeView?.SetSyncedCursor(true, RemoteCursorMode.Shape, activeRemoteCursor.Handle);
            activeCpuRenderer?.SetSyncedCursor(true, RemoteCursorMode.Shape, activeRemoteCursor.WpfCursor);
            ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "apply", update, "effective_mode=Shape reused=True");
            return;
        }

        RemoteSystemCursor next;
        try
        {
            var metadata = new CaptureMetadata(0, 0, [], [], 0, 0, true, update.PointerType,
                checked((uint)update.Width), checked((uint)update.Height), checked((uint)update.Pitch),
                update.HotspotX, update.HotspotY, rawShape);
            next = new RemoteSystemCursor(metadata, scale.ScaleX, scale.ScaleY);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or OverflowException)
        {
            ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "fallback", update,
                "event=remote-cursor-create-fallback reason=cursor_create effective_mode=Default", error);
            var old = activeRemoteCursor;
            activeRemoteCursor = null;
            currentPointerUpdate = new(RemoteCursorMode.Default, DisplayGeneration: update.DisplayGeneration);
            currentPointerRawShape = [];
            nativeView?.SetSyncedCursor(true, RemoteCursorMode.Default);
            activeCpuRenderer?.SetSyncedCursor(true, RemoteCursorMode.Default);
            old?.Dispose();
            return;
        }

        var previous = activeRemoteCursor;
        activeRemoteCursor = next;
        activeCursorScale = scale;
        currentPointerUpdate = update;
        currentPointerRawShape = rawShape;
        nativeView?.SetSyncedCursor(true, RemoteCursorMode.Shape, next.Handle);
        activeCpuRenderer?.SetSyncedCursor(true, RemoteCursorMode.Shape, next.WpfCursor);
        ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "apply", update,
            $"effective_mode=Shape dpi_rebuild={forceRebuild} scale_x={scale.ScaleX} scale_y={scale.ScaleY}");
        previous?.Dispose();
    }

    void RefreshPointerPresentation()
    {
        if (!GetCursorPos(out var point)) { SetPointerPresentation(false); return; }
        RefreshPointerPresentation(new Point(point.X, point.Y), WindowFromPoint(point),
            GetForegroundWindow() == new WindowInteropHelper(this).Handle);
    }

    void RefreshPointerPresentation(Point point, nint hit, bool foreground)
    {
        bool visible = false;
        if (desktopView && IsVisible && WindowState != WindowState.Minimized && foreground && !IsLocalPointer(point.X, point.Y))
        {
            var local = videoPanel.PointFromScreen(new Point(point.X, point.Y));
            var dpi = VisualTreeHelper.GetDpi(videoPanel);
            if (TryViewportLayout(out var layout) && layout.TryNormalize(local.X * dpi.DpiScaleX, local.Y * dpi.DpiScaleY, false, out _, out _))
            {
                // Reject overlapping windows/popups even when mouse capture routes moves here.
                visible = nativeView is { IsVisible: true } native
                    ? hit == native.Handle
                    : hit == new WindowInteropHelper(this).Handle && IsBitmapHit(local);
            }
        }
        SetPointerPresentation(visible);
    }

    bool IsBitmapHit(Point local)
    {
        DependencyObject? hit = videoPanel.InputHitTest(local) as DependencyObject;
        while (hit is not null)
        {
            if (ReferenceEquals(hit, image)) return true;
            hit = VisualTreeHelper.GetParent(hit);
        }
        return false;
    }

    void SetPointerPresentation(bool visible)
    {
        if (remotePointerVisible == visible) return;
        remotePointerVisible = visible;
        if (remotePointerSyncActive)
            ViewerSessionLog.Cursor(cursorDiagnosticSessionId, "visibility",
                detail: $"remote_presentation_active={visible} mode={currentPointerUpdate.Mode}");
        if (visible) pointerPresentationTimer?.Start();
        else pointerPresentationTimer?.Stop();
        pointerPresentationChanged?.Invoke(visible);
    }
}
