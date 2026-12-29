using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Viewer.Rendering;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private volatile bool _remotePointerVisible;
    private Action<bool>? _pointerPresentationChanged;
    private DispatcherTimer? _pointerPresentationTimer;
    private bool _remotePointerSyncActive;
    private string? _cursorDiagnosticSessionId;
    private RemotePointerUpdate _currentPointerUpdate = new(RemoteCursorMode.Default);
    private byte[] _currentPointerRawShape = [];
    private RemoteSystemCursor? _activeRemoteCursor;
    private (double ScaleX, double ScaleY) _activeCursorScale = (1.0, 1.0);
    private DpiScale? _cachedWindowDpi;
    private DpiScale? _cachedVideoPanelDpi;
    private (double X, double Y, nint Hit, bool NativeVisible, nint NativeHandle, int VideoWidth, int VideoHeight, ViewportOptions Viewport)? _lastPointerCheck;
    private CpuBitmapRenderer? _activeCpuRenderer;
    private Action<RemotePointerUpdate>? _pointerUpdateForVerification;
    internal (double ScaleX, double ScaleY)? CursorScaleOverrideForVerification;
    internal RemoteSystemCursor? ActiveRemoteCursorForTest => _activeRemoteCursor;
    internal RemoteCursorMode CurrentSyncedCursorModeForTest => _currentPointerUpdate.Mode;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(CursorPoint point);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private void ConfigurePointerPresentation()
    {
        // WPF and the native video child do not share mouse tracking. In particular,
        // crossing into non-client areas or another HWND can leave the last hit stale.
        // Recheck while a remote pointer is shown, even when video and mouse messages stop.
        _pointerPresentationTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _pointerPresentationTimer.Tick += (_, _) => RefreshPointerPresentation();
        Closed += (_, _) => { _pointerPresentationTimer.Stop(); EndRemotePointerSync(); };
        MouseMove += (_, _) => RefreshPointerPresentation();
        MouseLeave += (_, _) => SetPointerPresentation(false);
        Activated += (_, _) => RefreshPointerPresentation();
        Deactivated += (_, _) => SetPointerPresentation(false);
        DpiChanged += (_, _) =>
        {
            _cachedWindowDpi = null;
            _cachedVideoPanelDpi = null;
            _lastPointerCheck = null;
            RefreshRemoteCursorDpi();
        };
        LocationChanged += (_, _) => _lastPointerCheck = null;
        SizeChanged += (_, _) => _lastPointerCheck = null;
        videoPanel.SizeChanged += (_, _) => _lastPointerCheck = null;
        image.MouseEnter += (_, _) => RefreshPointerPresentation();
        image.MouseLeave += (_, _) => SetPointerPresentation(false);
    }

    private void BeginRemotePointerSync(bool active, CpuBitmapRenderer cpu, string? diagnosticSessionId = null)
    {
        EndRemotePointerSync();
        _activeCpuRenderer = cpu;
        _remotePointerSyncActive = active;
        _cursorDiagnosticSessionId = diagnosticSessionId;
        ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "presentation",
            detail: active ? "path=control_sync" : "path=legacy_video_metadata");
        _currentPointerUpdate = new(RemoteCursorMode.Default);
        _currentPointerRawShape = [];
        _activeCursorScale = ResolveRemoteCursorScale();
        if (active)
        {
            _nativeView?.SetSyncedCursor(true, RemoteCursorMode.Default);
            cpu.SetSyncedCursor(true, RemoteCursorMode.Default);
        }
    }

    private void EndRemotePointerSync()
    {
        var previous = _activeRemoteCursor;
        _activeRemoteCursor = null;
        _currentPointerUpdate = new(RemoteCursorMode.Default);
        _currentPointerRawShape = [];
        _remotePointerSyncActive = false;
        _cursorDiagnosticSessionId = null;
        _nativeView?.SetSyncedCursor(false);
        _activeCpuRenderer?.SetSyncedCursor(false);
        _activeCpuRenderer = null;
        previous?.Dispose();
    }

    internal void ResetSyncedPointerToDefault()
    {
        if (!_remotePointerSyncActive) return;
        ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "fallback", _currentPointerUpdate,
            "reason=display_reset effective_mode=Default");
        ApplySyncedPointerOnUi(new(RemoteCursorMode.Default, DisplayGeneration: _displaySession?.Generation ?? 0), []);
    }

    private (double ScaleX, double ScaleY) ResolveRemoteCursorScale()
    {
        if (CursorScaleOverrideForVerification is { } overridden)
            return overridden;
        var localDpi = _cachedWindowDpi ??= VisualTreeHelper.GetDpi(this);
        double localX = localDpi.PixelsPerInchX > 0 ? localDpi.PixelsPerInchX : 96.0;
        double localY = localDpi.PixelsPerInchY > 0 ? localDpi.PixelsPerInchY : 96.0;
        double remoteX = 96.0, remoteY = 96.0;
        if (_displaySession?.Snapshot is { Unavailable: false, Displays.Length: > 0 } state)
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
        if (!_remotePointerSyncActive) return;
        var nextScale = ResolveRemoteCursorScale();
        if (Math.Abs(nextScale.ScaleX - _activeCursorScale.ScaleX) < 0.01 &&
            Math.Abs(nextScale.ScaleY - _activeCursorScale.ScaleY) < 0.01)
            return;
        _activeCursorScale = nextScale;
        if (_currentPointerUpdate.Mode == RemoteCursorMode.Shape && _currentPointerRawShape.Length != 0)
            RebuildSyncedShapeCursor(_currentPointerUpdate, _currentPointerRawShape, forceRebuild: true);
    }

    internal void ApplySyncedPointerOnUi(RemotePointerUpdate update, byte[] rawShape)
    {
        if (!_remotePointerSyncActive) return;
        if (_displaySession is not null)
        {
            if (update.DisplayGeneration != 0 && update.DisplayGeneration < _displaySession.Generation)
            {
                ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "ignore", update, "reason=stale_display");
                return;
            }
            if (_displaySession.Snapshot.Unavailable && update.Mode != RemoteCursorMode.Default)
            {
                ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "fallback", update,
                    "reason=display_unavailable effective_mode=Default");
                update = new(RemoteCursorMode.Default, DisplayGeneration: _displaySession.Generation);
                rawShape = [];
            }
        }

        if (update.Mode == RemoteCursorMode.Shape && rawShape.Length != 0)
        {
            RebuildSyncedShapeCursor(update, rawShape, forceRebuild: false);
            return;
        }

        var previous = _activeRemoteCursor;
        _activeRemoteCursor = null;
        _currentPointerUpdate = update;
        _currentPointerRawShape = [];
        var effectiveMode = update.Mode is RemoteCursorMode.Hidden or RemoteCursorMode.HostManaged
            ? update.Mode
            : RemoteCursorMode.Default;
        _nativeView?.SetSyncedCursor(true, effectiveMode);
        _activeCpuRenderer?.SetSyncedCursor(true, effectiveMode);
        ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "apply", update, $"effective_mode={effectiveMode}");
        previous?.Dispose();
    }

    private void RebuildSyncedShapeCursor(RemotePointerUpdate update, byte[] rawShape, bool forceRebuild)
    {
        var scale = ResolveRemoteCursorScale();
        if (!forceRebuild &&
            _activeRemoteCursor is not null &&
            _currentPointerUpdate.Mode == RemoteCursorMode.Shape &&
            _currentPointerUpdate.PointerType == update.PointerType &&
            _currentPointerUpdate.Width == update.Width &&
            _currentPointerUpdate.Height == update.Height &&
            _currentPointerUpdate.Pitch == update.Pitch &&
            _currentPointerUpdate.HotspotX == update.HotspotX &&
            _currentPointerUpdate.HotspotY == update.HotspotY &&
            Math.Abs(scale.ScaleX - _activeCursorScale.ScaleX) < 0.01 &&
            Math.Abs(scale.ScaleY - _activeCursorScale.ScaleY) < 0.01 &&
            _currentPointerRawShape.AsSpan().SequenceEqual(rawShape))
        {
            _currentPointerUpdate = update;
            _nativeView?.SetSyncedCursor(true, RemoteCursorMode.Shape, _activeRemoteCursor.Handle);
            _activeCpuRenderer?.SetSyncedCursor(true, RemoteCursorMode.Shape, _activeRemoteCursor.WpfCursor);
            ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "apply", update, "effective_mode=Shape reused=True");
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
            ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "fallback", update,
                "event=remote-cursor-create-fallback reason=cursor_create effective_mode=Default", error);
            var old = _activeRemoteCursor;
            _activeRemoteCursor = null;
            _currentPointerUpdate = new(RemoteCursorMode.Default, DisplayGeneration: update.DisplayGeneration);
            _currentPointerRawShape = [];
            _nativeView?.SetSyncedCursor(true, RemoteCursorMode.Default);
            _activeCpuRenderer?.SetSyncedCursor(true, RemoteCursorMode.Default);
            old?.Dispose();
            return;
        }

        var previous = _activeRemoteCursor;
        _activeRemoteCursor = next;
        _activeCursorScale = scale;
        _currentPointerUpdate = update;
        _currentPointerRawShape = rawShape;
        _nativeView?.SetSyncedCursor(true, RemoteCursorMode.Shape, next.Handle);
        _activeCpuRenderer?.SetSyncedCursor(true, RemoteCursorMode.Shape, next.WpfCursor);
        ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "apply", update,
            $"effective_mode=Shape dpi_rebuild={forceRebuild} scale_x={scale.ScaleX} scale_y={scale.ScaleY}");
        previous?.Dispose();
    }

    private void RefreshPointerPresentation()
    {
        if (!GetCursorPos(out var point)) { SetPointerPresentation(false); return; }
        RefreshPointerPresentation(new Point(point.X, point.Y), WindowFromPoint(point),
            GetForegroundWindow() == new WindowInteropHelper(this).Handle);
    }

    private void RefreshPointerPresentation(Point point, nint hit, bool foreground)
    {
        if (!_desktopView || !IsVisible || WindowState == WindowState.Minimized || !foreground || IsLocalPointer(point.X, point.Y))
        {
            _lastPointerCheck = null;
            SetPointerPresentation(false);
            return;
        }
        var native = _nativeView;
        bool nativeVisible = native is { IsVisible: true };
        nint nativeHandle = nativeVisible ? native!.Handle : 0;
        var checkKey = (point.X, point.Y, hit, nativeVisible, nativeHandle, _viewportVideoWidth, _viewportVideoHeight, CurrentViewport);
        if (_lastPointerCheck is { } last && last == checkKey) return;
        _lastPointerCheck = checkKey;

        bool visible = false;
        var local = videoPanel.PointFromScreen(point);
        var dpi = _cachedVideoPanelDpi ??= VisualTreeHelper.GetDpi(videoPanel);
        if (TryViewportLayout(out var layout) && layout.TryNormalize(local.X * dpi.DpiScaleX, local.Y * dpi.DpiScaleY, false, out _, out _))
        {
            // Reject overlapping windows/popups even when mouse capture routes moves here.
            visible = nativeVisible
                ? hit == nativeHandle
                : hit == new WindowInteropHelper(this).Handle && IsBitmapHit(local);
        }
        SetPointerPresentation(visible);
    }

    private bool IsBitmapHit(Point local)
    {
        DependencyObject? hit = videoPanel.InputHitTest(local) as DependencyObject;
        while (hit is not null)
        {
            if (ReferenceEquals(hit, image)) return true;
            hit = VisualTreeHelper.GetParent(hit);
        }
        return false;
    }

    private void SetPointerPresentation(bool visible)
    {
        if (!visible) _lastPointerCheck = null;
        if (_remotePointerVisible == visible) return;
        _remotePointerVisible = visible;
        if (_remotePointerSyncActive)
            ViewerSessionLog.Cursor(_cursorDiagnosticSessionId, "visibility",
                detail: $"remote_presentation_active={visible} mode={_currentPointerUpdate.Mode}");
        if (visible) _pointerPresentationTimer?.Start();
        else _pointerPresentationTimer?.Stop();
        _pointerPresentationChanged?.Invoke(visible);
    }
}
