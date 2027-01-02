using Avalonia.Controls;
using Avalonia.Threading;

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

    internal async Task<bool> ShowAsync(Window owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close(false);
        }));
        return await ShowDialog<bool>(owner) && !ct.IsCancellationRequested;
    }
}
