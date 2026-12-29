using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using RelaxDesk.Core.Localization;
using RelaxDesk.SharedUI;

namespace RelaxDesk.HostShell.Connection;

internal sealed class TransferProgressWindow : Window
{
    private const int ExtendedStyle = -20, NoActivate = 0x08000000, MouseActivate = 0x0021;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint window, int index, int style);

    private readonly Action _cancelAction;
    private readonly Border _card;
    private readonly Border _badge;
    private readonly TextBlock _icon;
    private readonly TranslateTransform _iconFloat = new();
    private readonly TextBlock _name = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 1, 0, 0) };
    private readonly TextBlock _percent = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new(10, 0, 0, 0) };
    private readonly ProgressBar _bar = new() { Height = 6, Maximum = 100, Margin = new(0, 12, 0, 10) };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _cancel = new() { MinWidth = 88, Height = 30, Padding = new(14, 0, 14, 0), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
    private readonly DispatcherTimer _closeTimer;
    private bool _cancelling;
    private bool _terminal;
    private bool _iconAnimating;
    private bool _dismissing;
    private bool _dragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private string? _lastVisualPhase;

    internal string RequestId { get; }

    internal TransferProgressWindow(string requestId, string fileName, Action cancelAction)
    {
        RequestId = requestId;
        _cancelAction = cancelAction;
        Title = Text("Receiving");
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Height;
        Width = 412;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = Application.Current?.TryFindResource("FluentTextFont") as FontFamily
            ?? new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        FontSize = 13;

        var workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left + 12, workArea.Right - Width - 12);
        Top = Math.Max(workArea.Top + 12, workArea.Bottom - 200);
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (ActualHeight > 0)
                Top = Math.Max(area.Top + 12, area.Bottom - ActualHeight - 12);
        };

        _icon = new TextBlock
        {
            Text = "\uE896",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _iconFloat
        };
        _icon.SetResourceReference(TextBlock.ForegroundProperty, "ControlAccentText");

        _badge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _icon
        };
        _badge.SetResourceReference(Border.BackgroundProperty, "ControlSelection");

        var titleText = new TextBlock
        {
            Text = Title,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");

        _name.Text = fileName;
        _name.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(titleText);
        titleStack.Children.Add(_name);

        _percent.SetResourceReference(TextBlock.ForegroundProperty, "ControlAccentText");

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_badge, 0);
        Grid.SetColumn(titleStack, 1);
        Grid.SetColumn(_percent, 2);
        header.Children.Add(_badge);
        header.Children.Add(titleStack);
        header.Children.Add(_percent);

        _detail.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");

        var panel = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        panel.Children.Add(header);
        panel.Children.Add(_bar);
        panel.Children.Add(_detail);
        panel.Children.Add(_cancel);

        _card = new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.SizeAll,
            Child = panel,
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Direction = 270,
                Color = Colors.Black,
                Opacity = 0.22
            }
        };
        _card.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        _card.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
        _card.MouseLeftButtonDown += OnCardMouseLeftButtonDown;
        _card.MouseMove += OnCardMouseMove;
        _card.MouseLeftButtonUp += (_, _) => EndDrag();
        _card.LostMouseCapture += (_, _) => EndDrag();
        Content = _card;

        _cancel.Content = Text("Cancel");
        _cancel.SetResourceReference(StyleProperty, "CompactButton");
        _cancel.Cursor = Cursors.Hand;
        _cancel.Click += (_, _) =>
        {
            if (_terminal || _cancelling) return;
            _cancelling = true;
            _cancel.IsEnabled = false;
            _detail.Text = Text("Cancelling");
            _cancelAction();
        };

        Loaded += (_, _) => FluentMotion.PlaySlideIn(_card, offsetY: 18, durationMs: 200);
        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate);
            HwndSource.FromHwnd(handle).AddHook(KeepFocus);
        };

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            DismissSmoothly();
        };
        Closing += (_, _) =>
        {
            EndDrag();
            _closeTimer.Stop();
            SetIconMotion(false);
            if (!_terminal && !_cancelling)
            {
                _cancelling = true;
                _cancelAction();
            }
        };
    }

    private static nint KeepFocus(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != MouseActivate) return 0;
        handled = true;
        return 3; // MA_NOACTIVATE delivers the click without stealing desktop focus.
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_dismissing || e.ButtonState != MouseButtonState.Pressed || IsInsideCancel(e.OriginalSource as DependencyObject))
            return;
        _dragging = true;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _card.CaptureMouse();
        e.Handled = true;
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }
        Point currentScreen = PointToScreen(e.GetPosition(this));
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double nextLeft = _dragStartLeft + (currentScreen.X - _dragStartScreen.X) / dpi.DpiScaleX;
        double nextTop = _dragStartTop + (currentScreen.Y - _dragStartScreen.Y) / dpi.DpiScaleY;
        double minLeft = SystemParameters.VirtualScreenLeft;
        double maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Math.Max(ActualWidth, Width);
        double minTop = SystemParameters.VirtualScreenTop;
        double maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Math.Max(ActualHeight, 80);
        Left = Math.Clamp(nextLeft, minLeft, Math.Max(minLeft, maxLeft));
        Top = Math.Clamp(nextTop, minTop, Math.Max(minTop, maxTop));
    }

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (_card.IsMouseCaptured)
            _card.ReleaseMouseCapture();
    }

    private bool IsInsideCancel(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, _cancel)) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private static string Text(string key) => Strings.Get("Ui.ClipboardPaste." + key);

    private void SetIconMotion(bool active)
    {
        if (active == _iconAnimating) return;
        _iconAnimating = active;
        if (!active || !FluentMotion.IsEnabled)
        {
            _iconFloat.BeginAnimation(TranslateTransform.YProperty, null);
            _iconFloat.Y = 0;
            return;
        }

        var anim = new DoubleAnimation(0, 2.2, new Duration(TimeSpan.FromMilliseconds(720)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _iconFloat.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private void ApplyPhaseVisuals(string phase)
    {
        if (_lastVisualPhase == phase) return;
        _lastVisualPhase = phase;

        switch (phase)
        {
            case "transferring":
                _bar.IsIndeterminate = false;
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "ControlAccent");
                _badge.SetResourceReference(Border.BackgroundProperty, "ControlSelection");
                _icon.SetResourceReference(TextBlock.ForegroundProperty, "ControlAccentText");
                _icon.Text = "\uE896";
                SetIconMotion(true);
                break;
            case "verifying":
                _bar.IsIndeterminate = true;
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "ControlAccent");
                SetIconMotion(false);
                break;
            case "ready":
                _bar.IsIndeterminate = false;
                FluentMotion.AnimateProgress(_bar, 100, 140);
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "SuccessText");
                _badge.SetResourceReference(Border.BackgroundProperty, "StatusSuccessHalo");
                _icon.SetResourceReference(TextBlock.ForegroundProperty, "SuccessText");
                _icon.Text = "\uE73E";
                SetIconMotion(false);
                FluentMotion.PlayPopIn(_badge, fromScale: 0.78, durationMs: 180);
                break;
            case "paused":
                _bar.IsIndeterminate = false;
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "ControlAccent");
                _icon.Text = "\uE769";
                SetIconMotion(false);
                break;
            case "cancelling":
                SetIconMotion(false);
                break;
            default:
                _bar.IsIndeterminate = false;
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "DangerFill");
                _badge.SetResourceReference(Border.BackgroundProperty, "DangerSurface");
                _icon.SetResourceReference(TextBlock.ForegroundProperty, "DangerText");
                _icon.Text = phase == "cancelled" ? "\uE711" : "\uEA39";
                SetIconMotion(false);
                FluentMotion.PlayPopIn(_badge, fromScale: 0.85, durationMs: 160);
                break;
        }
    }

    private void DismissSmoothly()
    {
        if (_dismissing) return;
        _dismissing = true;
        EndDrag();
        SetIconMotion(false);
        FluentMotion.PlaySlideOut(_card, offsetY: 16, durationMs: 150, onCompleted: () =>
        {
            if (IsLoaded) Close();
        });
    }

    internal void UpdateProgress(string fileName, long bytes, long totalBytes, double bytesPerSecond, string phase)
    {
        if (_dismissing) return;
        if (!string.IsNullOrEmpty(fileName)) _name.Text = fileName;
        ApplyPhaseVisuals(phase);

        double pct = totalBytes <= 0 ? (phase == "ready" ? 100 : 0) : Math.Clamp(100.0 * bytes / totalBytes, 0, 100);
        if (phase == "transferring")
        {
            FluentMotion.AnimateProgress(_bar, pct, 140);
            _percent.Text = $"{Math.Round(pct):0}%";
        }
        else if (phase == "ready")
        {
            _percent.Text = "100%";
        }
        else if (phase == "verifying")
        {
            _percent.Text = string.Empty;
        }

        _terminal = phase is "ready" or "cancelled" or "failed" or "paused";
        _cancel.IsEnabled = phase == "transferring" && !_cancelling;
        _detail.Text = phase switch
        {
            "cancelling" => Text("Cancelling"),
            "transferring" => string.Format(Text("Progress"),
                bytes / 1048576.0, totalBytes / 1048576.0, bytesPerSecond / 1048576.0),
            "verifying" => Text("Verifying"),
            "ready" => Text("Ready"),
            "paused" => Text("Paused"),
            "cancelled" => Text("Cancelled"),
            _ => Text("Failed")
        };

        if (phase == "transferring" && !_cancelling && bytesPerSecond > 0 && totalBytes > bytes)
        {
            double seconds = (totalBytes - bytes) / bytesPerSecond;
            if (seconds < TimeSpan.FromDays(1).TotalSeconds)
                _detail.Text += Environment.NewLine + string.Format(Text("Remaining"), TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
        }

        if (_terminal && !_closeTimer.IsEnabled)
        {
            _closeTimer.Interval = TimeSpan.FromMilliseconds(phase == "failed" ? 4000 : 1200);
            _closeTimer.Start();
        }
    }
}
