using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.SharedUI;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Session;

internal sealed partial class SessionToolbar
{
    private void OwnerChanged(object? sender, EventArgs e) => UpdatePosition();
    private void OwnerClosed(object? sender, EventArgs e) => Dispose();

    private void Reveal()
    {
        if (!_expanded) _releaseInput?.Invoke();
        _expanded = true; _edgeSince = null; _keepUntil = DateTime.UtcNow.AddSeconds(1);
        UpdatePosition();
    }
    internal void BeginDrag(int screenX)
    {
        if (!_isFullScreen) return;
        _releaseInput?.Invoke(); Reveal(); _dragging = true;
        _dragStartX = screenX; _dragStartLeft = _left;
    }
    internal void MoveDrag(int screenX)
    {
        if (!_dragging) return;
        int available = Math.Max(0, _anchorWidth - _width);
        _preferences.HorizontalPosition = available == 0 ? .5 : Math.Clamp((double)(_dragStartLeft + screenX - _dragStartX - _anchorLeft) / available, 0, 1);
        UpdatePosition();
    }
    internal void EndDrag()
    {
        _dragging = false;
        if (Mouse.Captured == dragRegion) dragRegion.ReleaseMouseCapture();
        _keepUntil = DateTime.UtcNow.AddSeconds(1);
    }
    internal void Poll() => Tick(null, EventArgs.Empty);
    internal Action? PointerRegionChanged;
    internal Action? MenuClosed;

    private void Tick(object? sender, EventArgs e)
    {
        if (_microphoneMeterSource is { } capture && _microphoneMeter is { } meter)
        {
            meter.Value = capture.Peak;
            UpdateMicrophoneStatus();
        }
        var before = (IsVisible, _left, _top, _width, _height, ShortcutMenu.IsOpen);
        UpdatePointerRegion();
        if (!_disposed && before != (IsVisible, _left, _top, _width, _height, ShortcutMenu.IsOpen))
            PointerRegionChanged?.Invoke();
    }

    private void UpdatePointerRegion()
    {
        if (_disposed) return;
        if (_statisticsSource is not null &&
            (statisticsHud.Visibility == Visibility.Visible || ShortcutMenu.IsOpen || _pathsChanged is not null))
        {
            long nowTick = Environment.TickCount64;
            if (_lastConnectionInfoRefreshTick == 0 || nowTick - _lastConnectionInfoRefreshTick >= 500)
            {
                _lastConnectionInfoRefreshTick = nowTick;
                RefreshConnectionInfo();
            }
        }
        if (!_owner.IsVisible || _owner.WindowState == WindowState.Minimized || !ViewerOwnsForeground())
        {
            EndDrag(); ShortcutMenu.IsOpen = false; Hide(); _edgeSince = null;
            return;
        }
        if (!_isFullScreen) { Hide(); return; }
        if (!IsVisible) { Show(); UpdatePosition(force: true); }
        if (ShortcutMenu.IsOpen || _dragging || IsMouseCaptureWithin)
        {
            _keepUntil = DateTime.UtcNow.AddSeconds(1); return;
        }
        PixelPoint? pointer = TestPointer is null ? GetCursorPos(out var current) ? current : null : TestPointer();
        bool inside = pointer is {} p && p.X >= _left && p.X < _left + _width && p.Y >= _top && p.Y < _top + _height;
        var now = DateTime.UtcNow;
        if (inside)
        {
            if (!_pointerInside) _releaseInput?.Invoke();
            if (!_expanded)
            {
                _edgeSince ??= now;
                if (now - _edgeSince.Value >= TimeSpan.FromMilliseconds(200)) Reveal();
            }
            else _keepUntil = now.AddSeconds(1);
        }
        else
        {
            _edgeSince = null;
            if (_expanded && pin.IsChecked != true && showStatisticsHud.IsChecked != true && now >= _keepUntil) _expanded = false;
        }
        _pointerInside = inside;
        UpdatePosition();
    }

    private bool ViewerOwnsForeground()
    {
        nint foreground = GetForegroundWindow();
        nint viewer = new WindowInteropHelper(_owner).Handle;
        const uint rootOwner = 3;
        return _owner.IsActive || (foreground != 0 &&
            (foreground == _handle || (viewer != 0 && GetAncestor(foreground, rootOwner) == viewer)));
    }

    private void UpdatePosition(bool force = false)
    {
        if (_disposed || _handle == 0 || !_isFullScreen || !_owner.IsLoaded || _owner.WindowState == WindowState.Minimized) return;
        var content = (FrameworkElement)_owner.Content;
        if (content.ActualWidth <= 0) return;
        Point origin = content.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(_owner);
        _anchorLeft = (int)Math.Round(origin.X);
        _anchorWidth = (int)Math.Round(content.ActualWidth * dpi.DpiScaleX);
        int nextWidth = Math.Min((int)Math.Round(MaximumWidth * dpi.DpiScaleX), _anchorWidth);
        double expandedHeight = ExpandedHeight + (showStatisticsHud.IsChecked == true ? statisticsHud.Height : 0);
        int nextHeight = _expanded ? (int)Math.Round(expandedHeight * dpi.DpiScaleY) : 2;
        int nextLeft = _anchorLeft + (int)Math.Round(Math.Max(0, _anchorWidth - nextWidth) * _preferences.HorizontalPosition);
        int nextTop = (int)Math.Round(origin.Y);
        bool expandedChanged = _lastAnimatedExpanded.HasValue && _lastAnimatedExpanded.Value != _expanded;
        if (!force && !expandedChanged && (_left, _top, _width, _height) == (nextLeft, nextTop, nextWidth, nextHeight)) return;
        _lastAnimatedExpanded = _expanded;

        if (!FluentMotion.IsEnabled || !expandedChanged)
        {
            _collapseAnimationGeneration++;
            FluentMotion.ClearMotionState(bar);
            ApplyBarChrome(_expanded, nextLeft, nextTop, nextWidth, nextHeight, dpi);
            return;
        }

        if (_expanded)
        {
            _collapseAnimationGeneration++;
            ApplyBarChrome(true, nextLeft, nextTop, nextWidth, nextHeight, dpi);
            FluentMotion.PlaySlideIn(bar, offsetY: -expandedHeight, durationMs: 170);
        }
        else
        {
            int generation = ++_collapseAnimationGeneration;
            FluentMotion.PlaySlideOut(bar, offsetY: -expandedHeight, durationMs: 140, onCompleted: () =>
            {
                if (_disposed || _expanded || generation != _collapseAnimationGeneration) return;
                FluentMotion.ClearMotionState(bar);
                ApplyBarChrome(false, nextLeft, nextTop, nextWidth, 2, VisualTreeHelper.GetDpi(_owner));
                PointerRegionChanged?.Invoke();
            });
        }
    }

    private void ApplyBarChrome(bool expanded, int nextLeft, int nextTop, int nextWidth, int nextHeight, DpiScale dpi)
    {
        bar.Visibility = expanded ? Visibility.Visible : Visibility.Hidden;
        // Collapsed, the 2-pixel strip acts as an accent hint marking where the bar can be revealed.
        chrome.SetResourceReference(Border.BackgroundProperty, expanded ? "CardSurface" : "ControlAccent");
        chrome.BorderThickness = expanded ? new Thickness(1, 0, 1, 1) : new Thickness(0);
        Width = nextWidth / dpi.DpiScaleX; Height = nextHeight / dpi.DpiScaleY;
        UpdateLayout();
        if (SetWindowPos(_handle, 0, nextLeft, nextTop, nextWidth, nextHeight, 0x214))
            (_left, _top, _width, _height) = (nextLeft, nextTop, nextWidth, nextHeight);
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; _timer.Stop(); _timer.Tick -= Tick;
        _owner.LocationChanged -= OwnerChanged; _owner.SizeChanged -= OwnerChanged; _owner.StateChanged -= OwnerChanged; _owner.Closed -= OwnerClosed;
        ShortcutMenu.IsOpen = false; Close();
    }
}
