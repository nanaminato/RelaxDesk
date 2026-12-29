using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Localization;
using RelaxDesk.SharedUI;

namespace RelaxDesk.Viewer.Clipboard;

internal sealed class ClipboardLimitNoticeWindow : Window
{
    private const int ExtendedStyle = -20, NoActivate = 0x08000000, MouseActivate = 0x0021;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint window, int index, int style);

    private readonly Border _card;
    private readonly Button _closeButton;
    private readonly DispatcherTimer _closeTimer;
    private bool _dismissing;
    private bool _dragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    internal ClipboardLimitNoticeWindow(Window owner, int actualCount, int limit)
    {
        Owner = owner;
        Title = Strings.Get("Viewer.ClipboardFileLimitExceededTitle");
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Height;
        Width = 420;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = Application.Current?.TryFindResource("FluentTextFont") as FontFamily
            ?? new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        FontSize = 13;

        var iconFont = Application.Current?.TryFindResource("FluentIconFont") as FontFamily
            ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        var icon = new TextBlock
        {
            Text = "\uE7BA",
            FontFamily = iconFont,
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, "WarningText");

        var badge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = icon
        };
        badge.SetResourceReference(Border.BackgroundProperty, "StatusWarningHalo");

        var titleText = new TextBlock
        {
            Text = Title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");

        string bodyKey = limit >= ClipboardFiles.MaximumEntries
            ? "Viewer.ClipboardFileLimitExceededMaxHint"
            : "Viewer.ClipboardFileLimitExceededHint";
        var bodyText = new TextBlock
        {
            Text = Strings.Format(bodyKey, actualCount, limit),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        bodyText.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(titleText);
        textStack.Children.Add(bodyText);

        _closeButton = new Button
        {
            Content = "\uE8BB",
            FontFamily = iconFont,
            FontSize = 10,
            Width = 26,
            Height = 26,
            MinHeight = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = Cursors.Hand
        };
        _closeButton.Click += (_, _) => DismissSmoothly();

        var grid = new Grid { Margin = new Thickness(16, 14, 14, 14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(badge, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(_closeButton, 2);
        grid.Children.Add(badge);
        grid.Children.Add(textStack);
        grid.Children.Add(_closeButton);

        _card = new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.SizeAll,
            Child = grid,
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

        PositionNearOwner(owner);

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            DismissSmoothly();
        };

        Loaded += (_, _) =>
        {
            FluentMotion.PlaySlideIn(_card, offsetY: -14, durationMs: 200);
            _closeTimer.Start();
        };
        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate);
            HwndSource.FromHwnd(handle).AddHook(KeepFocus);
        };
        Closing += (_, _) =>
        {
            EndDrag();
            _closeTimer.Stop();
        };
    }

    private void PositionNearOwner(Window owner)
    {
        var workArea = SystemParameters.WorkArea;
        if (owner.WindowState == WindowState.Maximized || owner.ActualWidth <= 0)
        {
            Left = workArea.Left + (workArea.Width - Width) / 2;
            Top = workArea.Top + 48;
            return;
        }
        double targetLeft = owner.Left + (owner.ActualWidth - Width) / 2;
        double targetTop = owner.Top + 56;
        Left = Math.Clamp(targetLeft, workArea.Left + 12, Math.Max(workArea.Left + 12, workArea.Right - Width - 12));
        Top = Math.Clamp(targetTop, workArea.Top + 12, Math.Max(workArea.Top + 12, workArea.Bottom - 160));
    }

    private static nint KeepFocus(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != MouseActivate) return 0;
        handled = true;
        return 3; // MA_NOACTIVATE delivers the click without stealing focus.
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_dismissing || e.ButtonState != MouseButtonState.Pressed || IsInsideClose(e.OriginalSource as DependencyObject))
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

    private bool IsInsideClose(DependencyObject? source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, _closeButton)) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    internal void DismissSmoothly()
    {
        if (_dismissing) return;
        _dismissing = true;
        EndDrag();
        _closeTimer.Stop();
        FluentMotion.PlaySlideOut(_card, offsetY: -12, durationMs: 150, onCompleted: () =>
        {
            if (IsLoaded) Close();
        });
    }
}
