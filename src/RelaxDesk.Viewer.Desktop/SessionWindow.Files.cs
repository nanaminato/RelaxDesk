using RelaxDesk.Core.Localization;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly Button _prepareCopy = new() { Content = Strings.Get("Viewer.PrepareProtectedFolderCopy"), IsVisible = false };
    private readonly Button _transfer = new() { Content = Strings.Get("Desktop.Transfer") };
    private readonly Button _cancelTransfer = new() { Content = Strings.Get("Desktop.CancelTransfer"), IsVisible = false };
    private readonly TextBlock _fileStatus = new() { IsVisible = false, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private enum FileAction { SendFiles, SendFolder, Receive, Prepare }

    private void ConfigureTransfers()
    {
        var menu = new MenuFlyout();
        _transfer.Flyout = menu;
        _prepareCopy.Click += async (_, _) =>
        {
            if (!_transfer.IsEnabled || _current?.LocalFiles is null) return;
            _sessionMenu.Hide();
            await Transfer(FileAction.Prepare);
        };
        _sessionMenu.Opened += (_, _) =>
        {
            _transfer.IsVisible = _current?.Files?.Enabled == true;
            _prepareCopy.IsVisible = _transfer.IsVisible && _current?.LocalFiles is not null;
            _prepareCopy.IsEnabled = _transfer.IsEnabled;
        };
        _cancelTransfer.Click += (_, _) => _current?.Files?.Cancel();
        foreach (var (mode, label) in new (FileAction, string)[]
        {
            (FileAction.SendFiles, Strings.Get("Desktop.SendFiles")),
            (FileAction.SendFolder, Strings.Get("Desktop.SendFolder")),
            (FileAction.Receive, Strings.Get("Desktop.Receive")),
        })
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await Transfer(mode);
            menu.Items.Add(item);
        }
    }

    private async Task Transfer(FileAction mode)
    {
        var attempt = _current;
        if (attempt?.Files is not { Enabled: true } files)
        {
            _status.Text = Strings.Get("Desktop.FileUnavailable");
            return;
        }
        bool Current() => _current == attempt && !attempt.Token.IsCancellationRequested;
        bool receive = mode is FileAction.Receive or FileAction.Prepare;
        _transfer.IsEnabled = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            if (!Current()) return;
            var state = files.Status;
            if (state.Pending > 0)
                _fileStatus.Text = Strings.Format("Desktop.Progress", state.Completed, state.Count, state.CompletedBytes / 1048576d, state.TotalBytes / 1048576d);
        };
        try
        {
            var local = mode == FileAction.Prepare ? attempt.LocalFiles : null;
            string[] paths;
            if (mode == FileAction.Prepare)
            {
                if (local is null) return;
                var staging = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RelaxDesk", "Clipboard");
                paths = [Directory.CreateDirectory(staging).FullName];
            }
            else
            {
                IReadOnlyList<IStorageItem> selected = mode == FileAction.SendFiles
                    ? await StorageProvider.OpenFilePickerAsync(new() { Title = Strings.Get("Desktop.PickFiles"), AllowMultiple = true })
                    : await StorageProvider.OpenFolderPickerAsync(new()
                    {
                        Title = receive ? Strings.Get("Desktop.Destination") : Strings.Get("Desktop.PickFolder"),
                        AllowMultiple = false
                    });
                if (selected.Count == 0) return;
                try { paths = selected.Select(entry => entry.TryGetLocalPath() ?? throw new IOException()).ToArray(); }
                finally { foreach (var item in selected) item.Dispose(); }
            }
            if (!Current()) return;
            _fileStatus.IsVisible = _cancelTransfer.IsVisible = true;
            _fileStatus.Text = Strings.Get("Desktop.Preparing");
            timer.Start();
            var result = await (receive ? files.Receive(paths.Single(), local) : files.Send(paths));
            if (Current()) _fileStatus.Text = !receive ? Strings.Get("Desktop.Sent") :
                result is null ? Strings.Get("Desktop.CopyFirst") :
                local is not null ? Strings.Get("Ui.FileClipboardInput.Text266") : Strings.Format("Desktop.SavedTo", result);
        }
        catch (Exception error)
        {
            if (!Current()) return;
            _fileStatus.IsVisible = true;
            _fileStatus.Text = error switch
            {
                OperationCanceledException => Strings.Get("Desktop.Cancelled"),
                InvalidDataException => Strings.Get("Desktop.InvalidFiles"),
                TransferRejectedException { Code: "local-clipboard-changed" } => Strings.Get("Ui.FileClipboardTransfer.Text332"),
                TransferRejectedException { Code: "clipboard-changed" } => Strings.Get("Desktop.ClipboardChanged"),
                _ => Strings.Get("Desktop.TransferError")
            };
        }
        finally
        {
            timer.Stop();
            if (Current())
            {
                _transfer.IsEnabled = true;
                _cancelTransfer.IsVisible = false;
            }
        }
    }
}
