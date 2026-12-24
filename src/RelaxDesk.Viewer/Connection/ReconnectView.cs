using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Connection;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private ReconnectCover? _reconnectCover;
    private readonly Dictionary<string, (Rect Bounds, WindowState State)> _reconnectDisplays = new();

    // Called by the media worker, never by the UI thread or the steady-state render path.
    private static BitmapSource? SnapshotVideo(D3D11Renderer renderer, GpuVideoFrame frame, nint hwnd)
    {
        try
        {
            var (width, height) = NativeVideoHost.ClientSize(hwnd);
            var pixels = renderer.Snapshot(frame, width, height);
            if (pixels is null) return null;
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or ArgumentException or EntryPointNotFoundException)
        {
            ViewerSessionLog.Record("reconnect-snapshot-unavailable", error);
            return null;
        }
    }

    private void BeginReconnectView(BitmapSource? frame, bool signingIn = false)
    {
        if (_reconnectCover is not null || !_desktopView || !IsVisible || _smoke is not null) return;
        ReleaseHeldInputs();
        CloseTextInput();
        _localConnectionKeys.Clear();
        if (_sessionToolbar is not null) _sessionToolbar.IsEnabled = false;
        foreach (var view in _displayWindows.Where(v => !v.Closing))
            _reconnectDisplays[view.Region.DisplayId] = (view.Window.RestoreBounds, view.Window.WindowState);
        _reconnectCover = new ReconnectCover(this, videoPanel, frame, StopConnection, signingIn);
        _reconnectCover.Show();
    }

    private void FinishReconnectView(bool resumed)
    {
        if (_reconnectCover is not { } cover) return;
        cover.Dismiss();
        _reconnectCover = null;
        if (_sessionToolbar is not null) _sessionToolbar.IsEnabled = true;
        if (resumed)
        {
            RefreshDisplayMenu();
            if (IsActive) FocusRemoteSurface();
        }
        else
        {
            _reconnectDisplays.Clear();
            ShowConnectedView(false);
        }
    }

    private void RestoreReconnectDisplays()
    {
        if (_reconnectDisplays.Count == 0 || _displayWindows.Count > 0 || !CanOpenDisplayWindows) return;
        var regions = IndependentOnlyRegions();
        bool independent = regions.Length > 1;
        if (!independent && _displaySession is { Ready: true } session && _displayWindowFrame is { } current)
            regions = RelaxDesk.Core.Display.DisplayWindowLayout.Calculate(session.Snapshot, current.MaximumHeight);
        foreach (var region in regions)
        {
            if (!_reconnectDisplays.TryGetValue(region.DisplayId, out var layout)) continue;
            var bitmap = independent ? (_gpuViewportActive ? null :
                BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4)) : _displayWindowFrame?.Bitmap;
            OpenDisplayWindow(region, bitmap, independent);
            var window = _displayWindows[^1].Window;
            if (!layout.Bounds.IsEmpty)
            {
                window.Left = layout.Bounds.Left;
                window.Top = layout.Bounds.Top;
                window.Width = layout.Bounds.Width;
                window.Height = layout.Bounds.Height;
            }
            window.WindowState = layout.State;
        }
        _reconnectDisplays.Clear();
        RefreshDisplayMenu();
    }
}
