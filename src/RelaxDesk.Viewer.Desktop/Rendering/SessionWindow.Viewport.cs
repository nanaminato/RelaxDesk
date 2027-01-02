using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private static readonly int[] ZoomSteps = [0, 50, 75, 100, 125, 150, 200, 300, 400];
    private readonly Button _zoomMenu = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _customZoom = new() { MaxLength = 3, Width = 60 };
    private readonly Button _applyZoom = new() { Content = Strings.Get("Ui.SessionToolbar.Text228") };
    private readonly Dictionary<int, ToggleButton> _zoomChoices = [];
    private Action<int>? _changeZoom;
    private readonly Grid _canvas = new() { ColumnDefinitions = new("*,Auto"), RowDefinitions = new("*,Auto") };
    private readonly ScrollBar _panX = new() { Orientation = Orientation.Horizontal, Height = 12, AllowAutoHide = false, Visibility = ScrollBarVisibility.Hidden, IsVisible = false };
    private readonly ScrollBar _panY = new() { Orientation = Orientation.Vertical, Width = 12, AllowAutoHide = false, Visibility = ScrollBarVisibility.Hidden, IsVisible = false };
    private ViewportOptions _view = new();
    private int _sourceWidth, _sourceHeight;
    private bool _settingBars;

    private Button BuildZoomMenu()
    {
        var items = new StackPanel();
        void Choose(int percent)
        {
            _sessionMenu.Hide();
            _changeZoom?.Invoke(percent);
        }
        foreach (int percent in ZoomSteps)
        {
            var label = percent switch
            {
                0 => Strings.Get("Ui.SessionToolbar.Text490"),
                100 => Strings.Get("Ui.SessionToolbar.Text021"),
                _ => $"{percent}%"
            };
            var item = new ToggleButton { Content = label };
            SessionItem(item, "");
            item.Click += (_, _) => Choose(percent);
            _zoomChoices.Add(percent, item);
            items.Children.Add(item);
        }
        items.Children.Add(new Separator { Height = 1, Margin = new(0, 4) });
        _customZoom.MinHeight = _applyZoom.MinHeight = 28;
        _customZoom.MinWidth = 60;
        _customZoom.Padding = new(8, 3);
        _applyZoom.Padding = new(10, 3);
        _applyZoom.Classes.Add("accent");
        items.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, Margin = new(41, 8, 14, 8),
            Children =
            {
                new TextBlock { Text = Strings.Get("Ui.SessionToolbar.Text435"), VerticalAlignment = VerticalAlignment.Center },
                _customZoom, _applyZoom
            }
        });
        _applyZoom.Click += (_, _) =>
        {
            if (int.TryParse(_customZoom.Text, out int value) && value is >= 25 and <= 400) Choose(value);
            else
            {
                ToolTip.SetTip(_customZoom, Strings.Get("Ui.SessionToolbar.Text459"));
                _customZoom.Focus();
                _customZoom.SelectAll();
            }
        };
        _zoomMenu.Flyout = SessionSubmenu(items);
        return _zoomMenu;
    }

    private void ShowZoom(int percent)
    {
        _zoomMenu.Content = percent == 0 ? Strings.Get("Ui.SessionToolbar.Text389") :
            Strings.Format("Ui.SessionToolbar.Text388", percent);
        foreach (var (value, item) in _zoomChoices) item.IsChecked = value == percent;
        _customZoom.Text = (percent == 0 ? 100 : percent).ToString();
        ToolTip.SetTip(_customZoom, null);
    }

    private void ApplyZoom(int percent)
    {
        ShowZoom(percent);
        UpdateViewport(new(percent));
    }

    private Grid BuildViewport()
    {
        Grid.SetRow(_panX, 1);
        Grid.SetColumn(_panY, 1);
        _canvas.Children.Add(_videoSlot);
        _reconnect.PlacementTarget = _canvas;
        _canvas.Children.Add(_reconnect);
        var anchor = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new(0, 0, 0, 35), IsHitTestVisible = false };
        _canvas.Children.Add(anchor);
        _refreshPopup.PlacementTarget = anchor;
        _canvas.Children.Add(_refreshPopup);
        _canvas.SizeChanged += (_, _) => SizeReconnect();
        _canvas.Children.Add(_panX);
        _canvas.Children.Add(_panY);
        _panX.ValueChanged += (_, _) => Pan();
        _panY.ValueChanged += (_, _) => Pan();
        _canvas.SizeChanged += (_, _) => RefreshBounds();
        ScalingChanged += (_, _) => RefreshBounds();
        return _canvas;
    }

    private void RefreshBounds()
    {
        if (_sourceWidth > 0) UpdateViewport(_view with { });
    }

    private void SetFrameSize(int width, int height)
    {
        _sourceWidth = width;
        _sourceHeight = height;
        if (width == 0) _panX.IsVisible = _panY.IsVisible = false;
        // A first-frame size notification follows presentation. Preserve the
        // published viewport when no pan reset is needed, so the first input
        // does not race a redundant redraw.
        else if (_view.PanX == 0 && _view.PanY == 0) UpdateBars(_view);
        else UpdateViewport(_view with { PanX = 0, PanY = 0 });
    }

    private void Pan()
    {
        if (_settingBars || _sourceWidth == 0) return;
        UpdateViewport(_view with
        {
            PanX = _panX.Maximum > 0 ? _panX.Value / _panX.Maximum : .5,
            PanY = _panY.Maximum > 0 ? _panY.Value / _panY.Maximum : .5
        });
    }

    private void UpdateViewport(ViewportOptions view)
    {
        _view = view;
        _current?.SetViewport(view);
        UpdateBars(view);
    }

    private void UpdateBars(ViewportOptions view)
    {
        if (_sourceWidth == 0 || _canvas.Bounds.Width <= 0 || _canvas.Bounds.Height <= 0) return;
        bool horizontal = false, vertical = false;
        int width = 0, height = 0;
        // Each bar reduces the space available for the other axis.
        for (int i = 0; i < 3; i++)
        {
            width = (int)Math.Round((_canvas.Bounds.Width - (vertical ? _panY.Width : 0)) * RenderScaling);
            height = (int)Math.Round((_canvas.Bounds.Height - (horizontal ? _panX.Height : 0)) * RenderScaling);
            horizontal = _sourceWidth * view.Zoom / 100d > width;
            vertical = _sourceHeight * view.Zoom / 100d > height;
        }
        if (width is < 1 or > 8192 || height is < 1 or > 8192) return;
        var layout = VideoViewport.Calculate(width, height, _sourceWidth, _sourceHeight, view);
        static void Configure(ScrollBar bar, bool visible, int offset, int count, int total)
        {
            bar.Visibility = visible ? ScrollBarVisibility.Visible : ScrollBarVisibility.Hidden;
            bar.Maximum = total - count;
            bar.ViewportSize = count;
            bar.SmallChange = 1;
            bar.LargeChange = Math.Max(1, count * .9);
            bar.Value = offset;
            bar.IsVisible = visible;
        }
        _settingBars = true;
        try
        {
            Configure(_panX, horizontal, layout.SourceX, layout.SourceWidth, _sourceWidth);
            Configure(_panY, vertical, layout.SourceY, layout.SourceHeight, _sourceHeight);
        }
        finally { _settingBars = false; }
    }
}
