using RelaxDesk.SharedUI;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

public sealed partial class ComputerManagerWindow
{
    private const string ConnectionFileExtension = ".relaxdesk.json";
    private static string ConnectionFileFilter => $"{Strings.Get("Devices.ConnectionFile")}|*{ConnectionFileExtension}";

    private async void ImportConnectionClick(object sender, RoutedEventArgs args) => await Perform(ImportConnection);

    private async Task ImportConnection()
    {
        if (_collection is null) return;
        var picker = new OpenFileDialog { Filter = ConnectionFileFilter, Title = Strings.Get("Devices.ImportConnection") };
        if (picker.ShowDialog(this) != true) return;
        ComputerConnectionFile file;
        try
        {
            await using var stream = new FileStream(picker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, useAsync: true);
            if (stream.Length > ComputerConnectionFile.MaximumBytes)
                throw new InvalidDataException("Connection file is too large");
            byte[] data = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(data, _lifetime.Token);
            file = ComputerConnectionFile.Decode(data);
        }
        catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException)
        {
            LocalizedText.Bind(notice, "Text", "Devices.ConnectionFileInvalid");
            return;
        }
        await ImportConnectionFile(file);
    }

    private async Task ImportConnectionFile(ComputerConnectionFile file)
    {
        if (_shutdown || ConfirmConnectionFile(file) is not { } fingerprint || _shutdown) return;
        await Write(() => _library.Change(current =>
        {
            var device = file.CreateComputer(fingerprint, ComputerLibrary.DirectoryChoices(current));
            var servers = DeviceDirectoryCatalog.Merge(new DeviceDirectorySettings?[] { }
                .Concat(current.DirectoryServers ?? [])
                .Concat(file.Directory is { } primary ? [DeviceDirectorySettings.Parse(primary.Origin, primary.ServerId.ToString())] : [])
                .Concat(file.AdditionalDirectories?.Select(item =>
                    DeviceDirectorySettings.Parse(item.Origin, item.ServerId.ToString())) ?? [])
                .OfType<DeviceDirectorySettings>());
            return current with { Entries = [device, .. current.Entries], DirectoryServers = servers };
        }));
        LocalizedText.Bind(notice, "Text", "Devices.ConnectionFileImported");
        _ = Refresh();
    }

    private string? ConfirmConnectionFile(ComputerConnectionFile file)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = file.Name, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new ScrollViewer
        {
            Margin = new Thickness(0, 4, 0, 0),
            MaxHeight = 132,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = DescribeConnectionFileRoutes(file), TextWrapping = TextWrapping.Wrap }
        });
        if (file.HostFingerprint is { } expected)
        {
            panel.Children.Add(LocalizedText.Bind(new TextBlock { Margin = new Thickness(0, 12, 0, 4) },
                "Text", "Devices.ConnectionFileFingerprint"));
            panel.Children.Add(new TextBox { Text = expected, IsReadOnly = true, TextWrapping = TextWrapping.Wrap });
        }
        var instruction = new TextBlock { Margin = new Thickness(0, 12, 0, 4), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(LocalizedText.Bind(instruction, "Text", "Devices.ConnectionFileConfirm"));
        var input = new TextBox { MaxLength = 128 };
        System.Windows.Automation.AutomationProperties.SetLabeledBy(input, instruction);
        panel.Children.Add(input);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "DangerText");
        panel.Children.Add(LocalizedText.Bind(error, "Text", "Devices.ConnectionFileMismatch"));

        string title = Strings.Get("Devices.ImportConnection");
        var dialog = FluentDialog.CreateShell(this, title, panel, out var actions,
            width: 460, headerTone: FluentDialogTone.Security, headerTitle: title);
        string? fingerprint = null;
        var importBtn = FluentDialog.CreateButton(title, primary: true, isDefault: true, margin: new Thickness(0, 0, 8, 0));
        var cancelBtn = FluentDialog.CreateButton(Strings.Get("Common.Cancel"), isCancel: true);
        importBtn.Click += (_, _) =>
        {
            string candidate = input.Text.Trim().ToUpperInvariant();
            if (!DeviceDirectoryProtocol.IsHash(candidate) || file.HostFingerprint is { } pin && pin != candidate)
            {
                error.Visibility = Visibility.Visible;
                input.Focus();
                return;
            }
            fingerprint = candidate;
            dialog.DialogResult = true;
        };
        cancelBtn.Click += (_, _) => dialog.Close();
        actions.Children.Add(importBtn);
        actions.Children.Add(cancelBtn);
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true ? fingerprint : null;
    }

    internal static string DescribeConnectionFileRoutes(ComputerConnectionFile file)
    {
        string policy = Strings.Get(file.PathPreference switch
        {
            ConnectionPathPreference.DirectOnly => "Devices.DirectOnly",
            ConnectionPathPreference.RelayOnly => "Devices.RelayOnly",
            ConnectionPathPreference.SpecifiedDirect => "Devices.SpecifiedDirect",
            _ => "Common.Automatic"
        });
        static string DirectoryRoute(ConnectionFileDirectory directory) =>
            $"{directory.Origin} · {directory.DeviceId}";

        var rows = new List<string> { $"{Strings.Get("Devices.PathPreference")} · {policy}" };
        if (file.Endpoint is { } direct) rows.Add(direct.ToString());
        if (file.Directory is { } directory) rows.Add(DirectoryRoute(directory));
        if (file.RequiredDirectEndpoint is { } required)
            rows.Add($"{Strings.Get("Devices.RequiredEndpoint")} · {required}");
        if (file.AdditionalEndpoints is { Length: > 0 } addresses)
        {
            rows.Add(Strings.Get("Devices.AdditionalAddresses"));
            rows.AddRange(addresses.Select(address => address.ToString()));
        }
        if (file.AdditionalDirectories is { Length: > 0 } directories)
        {
            rows.Add(Strings.Get("Devices.DirectoryAliases"));
            rows.AddRange(directories.Select(DirectoryRoute));
        }
        return string.Join(Environment.NewLine, rows);
    }

    private async Task ExportConnection(SavedComputer device)
    {
        string name = string.Concat(device.Name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        var picker = new SaveFileDialog
        {
            Filter = ConnectionFileFilter, Title = Strings.Get("Devices.ExportConnection"),
            DefaultExt = ConnectionFileExtension, FileName = name + ConnectionFileExtension
        };
        if (picker.ShowDialog(this) != true) return;
        var file = await Task.Run(() => ComputerConnectionFile.From(device,
            device.VerifiedHostFingerprint is null && device.Relay is null
                ? PasswordLoginSettings.ReadServerPin(device.TrustKey) : null).Encode());
        string temporary = Path.Combine(Path.GetDirectoryName(picker.FileName)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, file, _lifetime.Token);
            File.Move(temporary, picker.FileName, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
