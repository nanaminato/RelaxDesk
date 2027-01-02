using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.Layout;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Presentation;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class ConfirmDialog : Window
{
    internal ConfirmDialog(string title, string? message, Control? body, string cancelText, string? acceptText,
        Func<string?>? validate = null, Action? onOpened = null, bool defaultToCancel = false)
    {
        InitializeComponent();
        Title = title;
        _heading.Text = title;
        if (!string.IsNullOrEmpty(message))
        {
            _message.Text = message;
            _message.IsVisible = true;
        }
        if (body is not null)
        {
            _body.Content = body;
            _body.IsVisible = true;
        }
        _cancel.Content = cancelText;
        _cancel.Click += (_, _) => Close(false);
        if (acceptText is null)
        {
            _accept.IsVisible = false;
            _cancel.IsDefault = true;
        }
        else
        {
            _accept.Content = acceptText;
            _accept.IsDefault = !defaultToCancel;
            _cancel.IsDefault = defaultToCancel;
            _accept.Click += (_, _) =>
            {
                if (validate?.Invoke() is { } error)
                {
                    _error.Text = error;
                    _error.IsVisible = true;
                    return;
                }
                Close(true);
            };
        }
        Opened += (_, _) =>
        {
            if (onOpened is not null) onOpened();
            else if (acceptText is null || defaultToCancel) _cancel.Focus();
        };
    }

    internal static ConfirmDialog ForRelay(string title, string body, string accept, AppearancePalette palette)
    {
        bool removing = title == Strings.Get("Directory.RemoveServer");
        bool certificate = title == Strings.Get("Directory.CertificateTitle");
        var dialog = new ConfirmDialog(title, body, null, Strings.Get("Common.Cancel"),
            removing ? accept : Strings.Get("Admission.Continue"), defaultToCancel: true)
        {
            Width = 444, Background = Brush.Parse(palette.Surface), Foreground = Brush.Parse(palette.Text)
        };
        ((DockPanel)dialog.Content!).Background = dialog.Background;
        dialog._footer.Background = Brush.Parse(palette.Layer);
        dialog._footer.BorderBrush = Brush.Parse(palette.Border);
        dialog._footer.Padding = new(24, 16);
        dialog._panel.Margin = new(24, 22);
        dialog._panel.Spacing = 14;
        dialog._actions.Children.Remove(dialog._accept);
        dialog._actions.Children.Insert(0, dialog._accept);
        RelayEditor.ApplyAccent(dialog, palette);
        if (removing)
        {
            dialog._accept.Classes.Remove("accent");
            dialog._accept.Foreground = Brush.Parse(palette == AppearancePalette.For(AppearanceTheme.Dark) ? "#FF99A4" : "#C42B1C");
        }
        var badge = new Border
        {
            Width = 32, Height = 32, CornerRadius = new(16), Background = Brush.Parse(palette.Selection),
            Child = new TextBlock
            {
                Text = certificate ? "\uE72E" : "\uE897", FontSize = 16,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Foreground = Brush.Parse(palette.AccentText), VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            }
        };
        dialog._heading.FontSize = 18;
        dialog._heading.VerticalAlignment = VerticalAlignment.Center;
        dialog._message.LineHeight = 20;
        dialog._panel.Children.Remove(dialog._heading);
        badge.Margin = new(0, 0, 12, 0);
        dialog._panel.Children.Insert(0, new DockPanel { Children = { badge, dialog._heading } });
        return dialog;
    }

    internal async Task<bool> ShowAsync(Window owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Icon = owner.Icon;
        RequestedThemeVariant = owner.RequestedThemeVariant;
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close(false);
        }));
        return await ShowDialog<bool>(owner) && !ct.IsCancellationRequested;
    }
}
