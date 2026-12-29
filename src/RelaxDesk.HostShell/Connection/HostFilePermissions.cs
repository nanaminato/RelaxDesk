using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using RelaxDesk.Core.Localization;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private readonly HostTransferDirectoryStore _transferDirectoryStore = HostTransferDirectoryStore.CurrentUser();
    private string? _selectedFileRoot;
    private string? _browseScope;
    private Window? _activeConflictDialog;
    private TransferProgressWindow? _activeUploadProgress;

    private SendToShortcut? _sendTo;

    private void UpdateSendTo(HostEvent change)
    {
        if (change.Kind == "send-to-ready" && change.SessionId != null && change.SessionId == Host.SessionId &&
            Guid.TryParseExact(change.RequestId, "N", out var id))
        {
            sendToStatus.Visibility = Visibility.Collapsed;
            _sendTo?.Dispose();
            _sendTo = null;
            try
            {
                _sendTo = new SendToShortcut(id, Host.ProcessId,
                    Environment.GetFolderPath(Environment.SpecialFolder.SendTo, Environment.SpecialFolderOption.Create));
                sendToStatus.Visibility = Visibility.Visible;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.Runtime.InteropServices.COMException or InvalidOperationException or System.Reflection.TargetInvocationException)
            {
                LocalizedText.Bind(transferDirectoryNotice, "Text", "Host.SendToFailure");
            }
        }
        else if (_sendTo != null && (change.Kind is "stopped" or "ended" or "listening" ||
            change.Kind == "session-ended" && change.SessionId == _displayedSessionId ||
            change.Kind == "send-to-ended" && change.RequestId == _sendTo.Id.ToString("N")))
        {
            _sendTo.Dispose();
            _sendTo = null;
            sendToStatus.Visibility = Visibility.Collapsed;
        }
    }

    private void ConfigureTransferDirectory()
    {
        RefreshTransferDirectoryDisplay();
        allowTransferBrowse.Unchecked += (_, _) => _browseScope = null;
        allowTransferBrowse.Checked += (_, _) =>
        {
            try
            {
                if (_selectedFileRoot == null) EnsureDefaultFileRoot();
                _browseScope = new WindowsFileRoot(_selectedFileRoot!).Scope;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                allowTransferBrowse.IsChecked = false;
                transferDirectoryNotice.Text = error.Message;
            }
        };
        browseTransferDirectory.Click += async (_, _) => await BrowseTransferDirectoryAsync();
        openTransferDirectory.Click += (_, _) => OpenTransferDirectoryInExplorer();
        resetTransferDirectory.Click += async (_, _) => await ResetTransferDirectoryAsync();
    }

    private void RefreshTransferDirectoryDisplay()
    {
        try
        {
            string effective = _selectedFileRoot ?? _transferDirectoryStore.ResolveEffectiveDirectory();
            _selectedFileRoot = effective;
            transferDirectoryPath.Text = effective;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            transferDirectoryPath.Text = HostTransferDirectoryStore.DefaultDirectory();
            transferDirectoryNotice.Text = error.Message;
        }
    }

    private void SetTransferDirectoryControlsEnabled(bool enabled)
    {
        browseTransferDirectory.IsEnabled = enabled;
        resetTransferDirectory.IsEnabled = enabled;
        allowTransferBrowse.IsEnabled = enabled;
    }

    private void EnsureDefaultFileRoot()
    {
        _selectedFileRoot = null;
        try
        {
            _selectedFileRoot = _transferDirectoryStore.ResolveEffectiveDirectory();
            transferDirectoryPath.Text = _selectedFileRoot;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new IOException("Cannot create the file transfer directory", error);
        }
    }

    private async Task BrowseTransferDirectoryAsync()
    {
        if (Host.Running || RestartPending)
        {
            LocalizedText.Bind(transferDirectoryNotice, "Text", "Ui.HostFilePermissions.Text451");
            return;
        }
        var dialog = new OpenFolderDialog
        {
            Title = Strings.Get("Host.TransferDirectoryTitle"),
            InitialDirectory = Directory.Exists(transferDirectoryPath.Text) ? transferDirectoryPath.Text : HostTransferDirectoryStore.DefaultDirectory()
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
        try
        {
            await SelectFileRoot(dialog.FolderName);
            _transferDirectoryStore.SaveCustomDirectory(_selectedFileRoot);
            transferDirectoryPath.Text = _selectedFileRoot!;
            LocalizedText.Bind(transferDirectoryNotice, "Text", "Host.TransferDirectorySaved");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            transferDirectoryNotice.Text = error.Message;
        }
    }

    private async Task ResetTransferDirectoryAsync()
    {
        if (Host.Running || RestartPending)
        {
            LocalizedText.Bind(transferDirectoryNotice, "Text", "Ui.HostFilePermissions.Text451");
            return;
        }
        try
        {
            await Task.Run(() => _transferDirectoryStore.SaveCustomDirectory(null));
            allowTransferBrowse.IsChecked = false;
            _selectedFileRoot = _transferDirectoryStore.ResolveEffectiveDirectory();
            transferDirectoryPath.Text = _selectedFileRoot;
            LocalizedText.Bind(transferDirectoryNotice, "Text", "Host.TransferDirectoryResetDone");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            transferDirectoryNotice.Text = error.Message;
        }
    }

    private void OpenTransferDirectoryInExplorer()
    {
        try
        {
            string target = _selectedFileRoot ?? _transferDirectoryStore.ResolveEffectiveDirectory();
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            transferDirectoryNotice.Text = error.Message;
        }
    }

    internal async Task SelectFileRoot(string directory)
    {
        if (Host.Running || RestartPending) throw new InvalidOperationException(Strings.Get("Ui.HostFilePermissions.Text451"));
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        await Task.Run(() =>
        {
            HostTransferDirectoryStore.ValidateDirectory(full);
            if (!Directory.Exists(full)) throw new IOException(Strings.Get("Ui.HostFilePermissions.Text465"));
            _ = new WindowsFileRoot(full);
        });
        if (Host.Running || RestartPending) throw new InvalidOperationException(Strings.Get("Ui.HostFilePermissions.Text120"));
        allowTransferBrowse.IsChecked = false;
        _selectedFileRoot = full;
        if (transferDirectoryPath is not null) transferDirectoryPath.Text = full;
    }

    private void CloseUploadConflictDialog()
    {
        if (_activeConflictDialog is { } dialog)
        {
            _activeConflictDialog = null;
            dialog.Close();
        }
    }

    private void CloseUploadProgressWindow()
    {
        if (_activeUploadProgress is { } progress)
        {
            _activeUploadProgress = null;
            progress.Close();
        }
    }

    private void UpdateUploadProgress(HostEvent change)
    {
        if (change.SessionId is not { } sessionId || change.RequestId is not { } requestId ||
            change.FileName is not { } fileName || change.Phase is not { } phase)
            return;
        if (_activeUploadProgress is null || _activeUploadProgress.RequestId != requestId)
        {
            if (phase is "ready" or "cancelled" or "failed" or "paused") return;
            CloseUploadProgressWindow();
            var window = new TransferProgressWindow(requestId, fileName, () => _ = Host.CancelUpload(sessionId, requestId));
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeUploadProgress, window)) _activeUploadProgress = null;
            };
            _activeUploadProgress = window;
            window.Show();
        }
        _activeUploadProgress.UpdateProgress(fileName, change.Bytes, change.TotalBytes, change.BytesPerSecond, phase);
    }

    private void PromptUploadConflict(string sessionId, string requestId, string fileName)
    {
        CloseUploadConflictDialog();
        string decision = "REJECT";
        bool decided = false;
        void Commit(string action, Window dialog)
        {
            if (decided) return;
            decided = true;
            decision = action;
            dialog.Close();
        }

        var root = new StackPanel();
        root.Children.Add(new TextBlock
        {
            Text = Strings.Format("Host.TransferConflictMessage", fileName),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21
        });
        var destination = new TextBlock
        {
            Text = _selectedFileRoot ?? transferDirectoryPath.Text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 0)
        };
        destination.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        root.Children.Add(destination);

        string title = Strings.Get("Host.TransferConflictTitle");
        var dialog = FluentDialog.CreateShell(null, title, root, out var actions, 510, FluentDialogTone.Warning, title);
        dialog.Topmost = true;
        var renameButton = FluentDialog.CreateButton(Strings.Get("Host.TransferConflictRename"), primary: true,
            isDefault: true, margin: new(0, 0, 8, 0));
        var overwriteButton = FluentDialog.CreateButton(Strings.Get("Host.TransferConflictOverwrite"), destructive: true,
            margin: new(0, 0, 8, 0));
        var cancelButton = FluentDialog.CreateButton(Strings.Get("Host.TransferConflictCancel"));
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Commit("REJECT", dialog); }
        };

        overwriteButton.Click += (_, _) => Commit("OVERWRITE", dialog);
        renameButton.Click += (_, _) => Commit("RENAME", dialog);
        cancelButton.Click += (_, _) => Commit("REJECT", dialog);

        actions.Children.Add(renameButton);
        actions.Children.Add(overwriteButton);
        actions.Children.Add(cancelButton);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(24) };
        timer.Tick += (_, _) => { timer.Stop(); Commit("REJECT", dialog); };
        dialog.Closed += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_activeConflictDialog, dialog)) _activeConflictDialog = null;
            _ = Host.DecideUploadConflict(sessionId, requestId, decision);
        };

        _activeConflictDialog = dialog;
        timer.Start();
        dialog.Show();
        dialog.Activate();
    }
}
