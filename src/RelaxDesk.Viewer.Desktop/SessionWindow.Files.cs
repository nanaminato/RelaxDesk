using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly Button _transfer = new() { Content = "文件传输" };
    private readonly Button _cancelTransfer = new() { Content = "取消传输", IsVisible = false };
    private readonly TextBlock _fileStatus = new() { IsVisible = false, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private enum FileAction { SendFiles, SendFolder, Receive }

    private void ConfigureTransfers()
    {
        var menu = new MenuFlyout();
        _transfer.Flyout = menu;
        _cancelTransfer.Click += (_, _) => _current?.Files?.Cancel();
        foreach (var (mode, label) in new (FileAction, string)[]
        {
            (FileAction.SendFiles, "发送文件到远端剪贴板…"),
            (FileAction.SendFolder, "发送文件夹到远端剪贴板…"),
            (FileAction.Receive, "接收远端已复制的文件或文件夹…")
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
            _status.Text = "文件通道尚未就绪或未获授权";
            return;
        }
        bool Current() => _current == attempt && !attempt.Token.IsCancellationRequested;
        bool receive = mode == FileAction.Receive;
        _transfer.IsEnabled = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            if (!Current()) return;
            var state = files.Status;
            if (state.Pending > 0)
                _fileStatus.Text = $"已完成 {state.Completed}/{state.Count} 项 · {state.CompletedBytes / 1048576d:F2} / {state.TotalBytes / 1048576d:F2} MiB";
        };
        try
        {
            IReadOnlyList<IStorageItem> selected = mode == FileAction.SendFiles
                ? await StorageProvider.OpenFilePickerAsync(new() { Title = "发送到远端剪贴板", AllowMultiple = true })
                : await StorageProvider.OpenFolderPickerAsync(new()
                {
                    Title = receive ? "选择本机保存位置" : "发送文件夹到远端剪贴板",
                    AllowMultiple = false
                });
            if (selected.Count == 0) return;
            string[] paths;
            try { paths = selected.Select(entry => entry.TryGetLocalPath() ?? throw new IOException()).ToArray(); }
            finally { foreach (var item in selected) item.Dispose(); }
            if (!Current()) return;
            _fileStatus.IsVisible = _cancelTransfer.IsVisible = true;
            _fileStatus.Text = "正在准备传输…";
            timer.Start();
            var result = await (receive ? files.Receive(paths.Single()) : files.Send(paths));
            if (Current()) _fileStatus.Text = !receive ? "已发送，请在远端文件夹中粘贴" :
                result is null ? "请先在远端资源管理器中复制文件或文件夹" : $"已保存到 {result}";
        }
        catch (Exception error)
        {
            if (!Current()) return;
            _fileStatus.IsVisible = true;
            _fileStatus.Text = error switch
            {
                OperationCanceledException => "传输已取消，已完成的文件会保留",
                InvalidDataException => "请检查文件名，单次最多选择 128 项且名称不能重复",
                TransferRejectedException { Code: "clipboard-changed" } => "远端剪贴板已更改，请重新发送",
                _ => "传输未完成，请检查文件权限、剪贴板和可用空间"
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
