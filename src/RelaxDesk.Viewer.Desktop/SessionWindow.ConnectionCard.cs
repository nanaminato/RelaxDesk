using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Connection;
using Avalonia.Threading;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private bool _connectionFailed;
    private ConnectionErrorDetails? _lastErrorDetails;

    private void ReopenFailedDevice(bool edit)
    {
        if (!_connectionFailed || _managerOwner is not { } manager || manager._managerClosing) return;
        SavedComputer? current;
        try { current = _library.Load().SingleOrDefault(item => item.Id == _managerId); }
        catch (Exception error) when (CredentialError(error))
        {
            _status.Text = Label("StorageError");
            return;
        }
        Close();
        if (current is not null) manager.OpenDevice(current, edit);
    }

    private void ShowConnectionCard(SavedComputer device, bool connecting)
    {
        _connectionFailed = !connecting;
        Title = device.Name + " — RelaxDesk";
        MinWidth = 420;
        Width = connecting ? 544 : 640;
        MinHeight = 360;
        Height = connecting ? MinHeight : 480;
        var backdrop = new Image
        {
            Stretch = Stretch.UniformToFill, Opacity = .42, Effect = new BlurEffect { Radius = 22 },
            RenderTransform = new ScaleTransform(1.08, 1.08)
        };
        bool dark = RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var dangerText = Brush.Parse(dark ? "#FF99A4" : "#C42B1C");
        var dangerSurface = Brush.Parse(dark ? "#442726" : "#FDE7E9");
        var icon = Glyph(connecting ? "\uE7F4" : "\uEA39", 26);
        icon.Foreground = connecting ? Brush.Parse(_palette.Accent) : dangerText;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var secondary = Brush.Parse(_palette.Secondary);
        var message = new TextBlock
        {
            Text = _status.Text, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Foreground = connecting ? secondary : dangerText, FontSize = 13
        };
        var indicator = new Grid { Width = 74, Height = 74, HorizontalAlignment = HorizontalAlignment.Center };
        indicator.Children.Add(new Border { Width = 62, Height = 62, CornerRadius = new(31), Child = icon,
            Background = connecting ? Brush.Parse(_palette.Selection) : dangerSurface });
        if (connecting)
        {
            var rotation = new RotateTransform();
            var ring = new Avalonia.Controls.Shapes.Arc
            {
                Width = 72, Height = 72, StrokeThickness = 2.5, SweepAngle = 105,
                Stroke = Brush.Parse(_palette.Accent), RenderTransform = rotation
            };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            timer.Tick += (_, _) => rotation.Angle = (rotation.Angle + 12) % 360;
            ring.AttachedToVisualTree += (_, _) => timer.Start();
            ring.DetachedFromVisualTree += (_, _) => timer.Stop();
            indicator.Children.Add(ring);
        }
        var cardContent = new StackPanel { Children =
        {
            indicator,
            new TextBlock { Text = device.Name, TextAlignment = TextAlignment.Center, FontSize = 20,
                FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 14, 0, 2) },
            new TextBlock { Text = device.Endpoint?.ToString() ?? device.Relay?.DeviceId,
                Foreground = secondary, FontSize = 12.5, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 0, 0, 16) },
            new ProgressBar { Width = 220, Height = 4, IsIndeterminate = connecting, IsVisible = connecting,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 0, 0, 12) },
            message
        }};
        if (!connecting && _lastErrorDetails is { } details)
        {
            var report = details.Report();
            var copyFeedback = new TextBlock { FontSize = 11.5, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center };
            var copy = new Button { Content = Strings.Get("Viewer.CopyDiagnostics") };
            var clear = new Button { Content = Strings.Get("Viewer.ClearDetails") };
            copy.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    var text = report.Length > 2048 ? report[..2048] : report;
                    await clipboard.SetTextAsync(text);
                    copyFeedback.Text = Strings.Get("Ui.ConnectionErrorPanel.Text215");
                }
            };
            var reportBox = new TextBox
            {
                Text = report, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MaxHeight = 190, FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"), FontSize = 11.5
            };
            var expander = new Expander
            {
                Header = Strings.Get("Viewer.ErrorDetails"), Margin = new(0, 14, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        reportBox,
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { copy, clear } },
                        copyFeedback
                    }
                }
            };
            clear.Click += (_, _) =>
            {
                _lastErrorDetails = null;
                cardContent.Children.Remove(expander);
            };
            cardContent.Children.Add(expander);
        }
        var card = new Border
        {
            MaxWidth = connecting ? 420 : 580, Margin = new(24, 16), CornerRadius = new(12), Padding = new(24, 16),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
            Child = cardContent
        };
        backdrop.PropertyChanged += (_, e) =>
        {
            if (e.Property != Image.SourceProperty || backdrop.Source is null) return;
            card.Background = Brush.Parse(_palette.Surface);
            card.BorderBrush = Brush.Parse(_palette.Border);
            card.BorderThickness = new(1);
        };
        var retry = new Button { Content = Label("Retry") };
        var edit = new Button { Content = Label("Edit") };
        retry.IsVisible = edit.IsVisible = !connecting;
        var close = new Button { Content = connecting ? Strings.Get("Common.Cancel") : Label("Close"), IsCancel = true };
        retry.Click += (_, _) => ReopenFailedDevice(false);
        edit.Click += (_, _) => ReopenFailedDevice(true);
        close.Click += (_, _) => Close();
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Margin = new(24, 8, 24, 20), Children = { retry, edit, close }
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        var panel = new DockPanel { Children = { footer, new Grid { ClipToBounds = true, Children =
        {
            backdrop, new Border { Background = Background, Opacity = .58 },
            new ScrollViewer { Content = card, VerticalAlignment = VerticalAlignment.Center }
        }}}};
        // The outgoing card invalidates pending thumbnails when it detaches.
        panel.AttachedToVisualTree += (_, _) => AddWallpaper(backdrop, device.Id);
        var binding = message.Bind(TextBlock.TextProperty, _status.GetObservable(TextBlock.TextProperty));
        panel.DetachedFromVisualTree += (_, _) =>
        {
            binding.Dispose();
            ClearWallpapers();
        };
        Content = panel;
        _managerOwner?.UpdateBadges();
        close.Focus();
    }
}
