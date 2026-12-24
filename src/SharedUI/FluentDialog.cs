using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.SharedUI;

internal enum FluentDialogTone
{
    Info,
    Question,
    Warning,
    Error,
    Security
}

/// <summary>
/// Modern Microsoft Win11 Fluent-styled modal dialog helper shared by Viewer and HostShell.
/// Automatically tracks DesktopAppearance Light/Dark resources and applies Win11 dark title bars.
/// </summary>
internal static class FluentDialog
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    public static void ApplyModernChrome(Window window)
    {
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;
        window.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        window.FontSize = 14;
        window.SetResourceReference(Control.BackgroundProperty, "AppBackground");
        window.SetResourceReference(Control.ForegroundProperty, "ControlText");
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == 0) return;
            int dark = DesktopAppearance.IsDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            int round = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        };
    }

    public static Window CreateShell(Window? owner, string title, UIElement body, out StackPanel actions,
        double width = 440, FluentDialogTone? headerTone = null, string? headerTitle = null)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var contentHost = new Border
        {
            Padding = new Thickness(24, 22, 24, 22),
            Child = BuildBodyLayout(body, headerTone, headerTitle)
        };
        contentHost.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        Grid.SetRow(contentHost, 0);
        root.Children.Add(contentHost);

        var divider = new Border { Height = 1 };
        divider.SetResourceReference(Border.BackgroundProperty, "SubtleDivider");
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var footer = new Border
        {
            Padding = new Thickness(24, 16, 24, 16),
            Child = actions
        };
        footer.SetResourceReference(Border.BackgroundProperty, "LayerSurface");
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        var validOwner = owner is { IsVisible: true } ? owner : null;
        var dialog = new Window
        {
            Owner = validOwner,
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = validOwner is null,
            WindowStartupLocation = validOwner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Content = root
        };
        ApplyModernChrome(dialog);
        FluentMotion.AttachDialogEntrance(dialog);
        return dialog;
    }

    public static Button CreateButton(string text, bool primary = false, bool destructive = false,
        bool isDefault = false, bool isCancel = false, Thickness? margin = null)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 96,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Height = 32,
            Padding = new Thickness(16, 0, 16, 0),
            IsDefault = isDefault,
            IsCancel = isCancel,
            Margin = margin ?? new Thickness(0),
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            FontSize = 14,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        // Use the same foreground and interaction states as the main windows.
        button.SetResourceReference(FrameworkElement.StyleProperty,
            destructive ? "DangerButton" : primary ? "PrimaryButton" : "ModernButton");
        return button;
    }

    public static void ShowMessage(Window? owner, string message, string title,
        FluentDialogTone tone = FluentDialogTone.Info, string? okText = null)
    {
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");

        var dialog = CreateShell(owner, title, text, out var actions, width: 440, headerTone: tone, headerTitle: title);
        var ok = CreateButton(okText ?? Strings.Get("Admission.Continue"), primary: true, isDefault: true, isCancel: true);
        ok.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(ok);
        dialog.ShowDialog();
    }

    public static bool Confirm(Window? owner, string message, string title,
        string? confirmText = null, string? cancelText = null,
        FluentDialogTone tone = FluentDialogTone.Question,
        bool defaultConfirm = false, bool destructive = false,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var dialog = CreateConfirmation(owner, message, title, confirmText, cancelText, tone, defaultConfirm, destructive);
        using var registration = cancellation.CanBeCanceled
            ? cancellation.Register(() => _ = dialog.Dispatcher.BeginInvoke(() => { if (dialog.IsVisible) dialog.Close(); }))
            : default;

        bool result = dialog.ShowDialog() == true;
        cancellation.ThrowIfCancellationRequested();
        return result;
    }

    internal static Window CreateConfirmation(Window? owner, string message, string title,
        string? confirmText = null, string? cancelText = null, FluentDialogTone tone = FluentDialogTone.Question,
        bool defaultConfirm = false, bool destructive = false)
    {
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");

        var dialog = CreateShell(owner, title, text, out var actions, width: 460, headerTone: tone, headerTitle: title);
        var confirm = CreateButton(
            confirmText ?? Strings.Get("Admission.Continue"),
            primary: !destructive,
            destructive: destructive,
            isDefault: defaultConfirm,
            margin: new Thickness(0, 0, 8, 0));
        var cancel = CreateButton(
            cancelText ?? Strings.Get("Common.Cancel"),
            primary: false,
            isDefault: !defaultConfirm,
            isCancel: true);

        confirm.Click += (_, _) => dialog.DialogResult = true;
        cancel.Click += (_, _) => dialog.DialogResult = false;
        actions.Children.Add(confirm);
        actions.Children.Add(cancel);

        return dialog;
    }

    private static UIElement BuildBodyLayout(UIElement body, FluentDialogTone? headerTone, string? headerTitle)
    {
        if (headerTone is null && string.IsNullOrWhiteSpace(headerTitle))
            return body;

        var stack = new StackPanel();
        var headerRow = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (headerTone is { } tone)
        {
            var badge = CreateToneBadge(tone);
            badge.Margin = new Thickness(0, 0, 12, 0);
            Grid.SetColumn(badge, 0);
            headerRow.Children.Add(badge);
        }

        if (!string.IsNullOrWhiteSpace(headerTitle))
        {
            var titleBlock = new TextBlock
            {
                Text = headerTitle,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "ControlText");
            Grid.SetColumn(titleBlock, 1);
            headerRow.Children.Add(titleBlock);
        }

        stack.Children.Add(headerRow);
        stack.Children.Add(body);
        return stack;
    }

    private static Border CreateToneBadge(FluentDialogTone tone)
    {
        (string glyph, string fgKey, string bgKey) = tone switch
        {
            FluentDialogTone.Warning => ("\uE7BA", "WarningText", "ControlHover"),
            FluentDialogTone.Error => ("\uEA39", "DangerText", "DangerSurface"),
            FluentDialogTone.Security => ("\uE72E", "ControlAccentText", "ControlSelection"),
            FluentDialogTone.Question => ("\uE897", "ControlAccentText", "ControlSelection"),
            _ => ("\uE946", "ControlAccentText", "ControlSelection")
        };

        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        var badge = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon
        };
        badge.SetResourceReference(Border.BackgroundProperty, bgKey);
        return badge;
    }
}
