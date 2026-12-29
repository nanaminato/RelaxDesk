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
using RelaxDesk.Windows.Clipboard;

namespace RelaxDesk.Viewer.Clipboard;

internal sealed class ClipboardPasteWindow : Window
{
    private const int ExtendedStyle = -20, NoActivate = 0x08000000, MouseActivate = 0x0021;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint window, int index, int style);

    private readonly ClipboardPasteProgress _paste;
    private readonly bool _sending;
    private readonly CancellationToken _session;
    private readonly DispatcherTimer _timer;
    private readonly Border _card;
    private readonly Border _badge;
    private readonly TextBlock _icon;
    private readonly TranslateTransform _iconFloat = new();
    private readonly TextBlock _percent = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressBar _bar = new() { Height = 6, Maximum = 100, Margin = new(0, 12, 0, 10) };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly Button _cancel = new() { MinWidth = 88, Height = 30, Padding = new(14, 0, 14, 0), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
    private long _finishedAt = -1;
    private bool _iconAnimating;
    private bool _dismissing;
    private bool _dragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private ClipboardPasteProgress.Phase? _lastVisualPhase;

    internal ClipboardPasteWindow(Window owner, ClipboardPasteProgress paste, bool sending, CancellationToken session)
    {
        _paste = paste;
        _sending = sending;
        _session = session;
        Owner = owner;
        Title = Text(sending ? "Sending" : "Receiving");
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;
        Width = 412;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        FontSize = 13;

        _icon = new TextBlock
        {
            Text = sending ? "\uE898" : "\uE896",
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
            CornerRadius = new CornerRadius(17),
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

        var fileNameText = new TextBlock
        {
            Text = paste.Name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0)
        };
        fileNameText.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(titleText);
        titleStack.Children.Add(fileNameText);

        _percent.SetResourceReference(TextBlock.ForegroundProperty, "ControlAccentText");
        _percent.Margin = new Thickness(10, 0, 0, 0);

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

        _cancel.Content = Text("Cancel");
        _cancel.SetResourceReference(FrameworkElement.StyleProperty, "CompactButton");
        _cancel.Cursor = Cursors.Hand;
        _cancel.Click += (_, _) => { paste.Cancel(); Refresh(); };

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

        Loaded += (_, _) => FluentMotion.PlaySlideIn(_card, offsetY: 16, durationMs: 200);
        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate);
            HwndSource.FromHwnd(handle).AddHook(KeepFocus);
        };
        Closing += (_, _) =>
        {
            EndDrag();
            SetIconMotion(false);
            paste.Cancel();
        };
        Closed += (_, _) => _timer!.Stop();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => Refresh(), Dispatcher);
        _timer.Start();
        Refresh();
    }

    private static nint KeepFocus(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != MouseActivate) return 0;
        handled = true;
        return 3; // MA_NOACTIVATE delivers the click without changing focus.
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
        Left = _dragStartLeft + (currentScreen.X - _dragStartScreen.X) / dpi.DpiScaleX;
        Top = _dragStartTop + (currentScreen.Y - _dragStartScreen.Y) / dpi.DpiScaleY;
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

        double delta = _sending ? -2.2 : 2.2;
        var anim = new DoubleAnimation(0, delta, new Duration(TimeSpan.FromMilliseconds(720)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _iconFloat.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private void ApplyPhaseVisuals(ClipboardPasteProgress.Phase phase)
    {
        if (_lastVisualPhase == phase) return;
        _lastVisualPhase = phase;

        switch (phase)
        {
            case ClipboardPasteProgress.Phase.Transferring:
                _bar.IsIndeterminate = false;
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "ControlAccent");
                _badge.SetResourceReference(Border.BackgroundProperty, "ControlSelection");
                _icon.SetResourceReference(TextBlock.ForegroundProperty, "ControlAccentText");
                _icon.Text = _sending ? "\uE898" : "\uE896";
                SetIconMotion(true);
                break;
            case ClipboardPasteProgress.Phase.Verifying:
                _bar.IsIndeterminate = true;
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "ControlAccent");
                SetIconMotion(false);
                break;
            case ClipboardPasteProgress.Phase.Ready:
                _bar.IsIndeterminate = false;
                FluentMotion.AnimateProgress(_bar, 100, 140);
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "SuccessText");
                _badge.SetResourceReference(Border.BackgroundProperty, "StatusSuccessHalo");
                _icon.SetResourceReference(TextBlock.ForegroundProperty, "SuccessText");
                _icon.Text = "\uE73E";
                SetIconMotion(false);
                FluentMotion.PlayPopIn(_badge, fromScale: 0.78, durationMs: 180);
                break;
            default:
                _bar.IsIndeterminate = false;
                _bar.SetResourceReference(ProgressBar.ForegroundProperty, "DangerFill");
                _badge.SetResourceReference(Border.BackgroundProperty, "DangerSurface");
                _icon.SetResourceReference(TextBlock.ForegroundProperty, "DangerText");
                _icon.Text = phase == ClipboardPasteProgress.Phase.Cancelled ? "\uE711" : "\uEA39";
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
        _timer.Stop();
        SetIconMotion(false);
        FluentMotion.PlaySlideOut(_card, offsetY: 14, durationMs: 150, onCompleted: () =>
        {
            if (IsLoaded) Close();
        });
    }

    private void Refresh()
    {
        if (_dismissing) return;
        if (_session.IsCancellationRequested) { if (IsVisible) Close(); return; }
        var state = _paste.Current;
        ApplyPhaseVisuals(state.State);

        double pct = _paste.TotalBytes == 0 ? (state.State == ClipboardPasteProgress.Phase.Ready ? 100 : 0) : Math.Clamp(100.0 * state.Bytes / _paste.TotalBytes, 0, 100);
        if (state.State == ClipboardPasteProgress.Phase.Transferring)
        {
            FluentMotion.AnimateProgress(_bar, pct, 140);
            _percent.Text = $"{Math.Round(pct):0}%";
        }
        else if (state.State == ClipboardPasteProgress.Phase.Ready)
        {
            _percent.Text = "100%";
        }
        else if (state.State == ClipboardPasteProgress.Phase.Verifying)
        {
            _percent.Text = string.Empty;
        }

        _cancel.IsEnabled = state.State == ClipboardPasteProgress.Phase.Transferring && !state.Cancelling;
        _detail.Text = state.State switch
        {
            ClipboardPasteProgress.Phase.Transferring when state.Cancelling => Text("Cancelling"),
            ClipboardPasteProgress.Phase.Transferring => string.Format(Text("Progress"),
                state.Bytes / 1048576.0, _paste.TotalBytes / 1048576.0, state.BytesPerSecond / 1048576.0),
            ClipboardPasteProgress.Phase.Verifying => Text("Verifying"),
            ClipboardPasteProgress.Phase.Ready => Text(_sending ? "Sent" : "Ready"),
            ClipboardPasteProgress.Phase.Cancelled => Text("Cancelled"),
            _ => Text("Failed")
        };
        if (state is { State: ClipboardPasteProgress.Phase.Transferring, Cancelling: false, BytesPerSecond: > 0 } &&
            _paste.TotalBytes > state.Bytes)
        {
            double seconds = (_paste.TotalBytes - state.Bytes) / state.BytesPerSecond;
            if (seconds < TimeSpan.FromDays(1).TotalSeconds)
                _detail.Text += Environment.NewLine + string.Format(Text("Remaining"), TimeSpan.FromSeconds(Math.Ceiling(seconds)).ToString(@"hh\:mm\:ss"));
        }

        if (state.State is ClipboardPasteProgress.Phase.Transferring or ClipboardPasteProgress.Phase.Verifying) return;
        long now = Environment.TickCount64;
        if (_finishedAt < 0) _finishedAt = now;
        if (now - _finishedAt >= (state.State == ClipboardPasteProgress.Phase.Failed ? 4000 : 1200)) DismissSmoothly();
    }
}
