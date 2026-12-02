using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core;
using RelaxDesk.Core.Localization;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal sealed record ComputerEdit(SavedComputer Device, string Password, bool Remember, bool Connect, string? TrustReset)
{
    public override string ToString() => "ComputerEdit [credentials redacted]";
}

public sealed partial class ViewerWindow
{
    readonly bool managedComputer;
    bool managedSession;
    string? managedName, pendingTrustReset;
    Action? EditorEndpointChanged;
    ViewerPreferences? appliedDevicePreferences;
    internal Action<ViewerPreferences, ViewerPreferences>? ManagedPreferencesChanged { get; set; }
    internal Action? ManagedConnected { get; set; }
    internal Action<ConnectionPhase>? ManagedPhaseChanged { get; set; }
    internal Action<DecodedMedia>? ThumbnailFrame { get; set; }
    internal string ConnectionMessage => status.Text;
    internal ConnectionPhase CurrentPhase => connectionPhase;

    void ApplyComputer(SavedComputer device)
    {
        preferences = device.Preferences;
        ApplyPreferences();
        if (device.Endpoint is { } endpoint)
        {
            host.Text = endpoint.Address;
            port.Text = endpoint.Port.ToString();
        }
        SetRelayTarget(device.Relay);
        loginName.Text = device.UserName;
    }

    internal ComputerEdit? EditComputer(Window owner, SavedComputer? device, ViewerCredential? credential, ViewerPreferences defaults)
    {
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        LocalizedText.Bind(this, nameof(Title), device is null ? "Devices.Add" : "Devices.Edit");
        if (device is not null) ApplyComputer(device);
        else
        {
            preferences = defaults;
            ApplyPreferences();
            host.Clear();
        }
        connectionHistoryPanel.Visibility = diagnosticLogging.Visibility = languageSelector.Visibility = Visibility.Collapsed;
        if (languageSelector.Parent is UIElement row) row.Visibility = Visibility.Collapsed;
        if (credential is not null)
        {
            if (loginName.Text.Length == 0) loginName.Text = credential.UserName;
            token.Password = credential.Password;
            rememberCredentials.IsChecked = true;
        }
        loginName.TextChanged += (_, _) => token.Clear();
        void EndpointChanged()
        {
            token.Clear();
            pendingTrustReset = null;
            resetPin.IsEnabled = true;
        }
        EditorEndpointChanged = EndpointChanged;
        host.TextChanged += (_, _) => EndpointChanged();
        port.TextChanged += (_, _) => EndpointChanged();

        var name = new TextBox { MaxLength = 96, Text = device?.Name ?? "" };
        var nameLabel = LocalizedText.Bind(new Label { Target = name, Padding = new Thickness(0, 0, 0, 4) }, "Content", "Devices.Name");
        var form = (StackPanel)signInForm;
        form.Children.Insert(0, name);
        form.Children.Insert(0, nameLabel);
        name.Margin = new Thickness(0, 0, 0, 12);

        var height = new ComboBox { SelectedValuePath = "Tag", Margin = new Thickness(0, 0, 0, 10) };
        height.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Common.Automatic"));
        foreach (int pixels in new[] { 720, 1080, 1440, 2160 })
            height.Items.Add(new ComboBoxItem { Content = $"{pixels}p", Tag = pixels });
        height.SelectedValue = preferences.VideoMaximumHeight ?? 0;
        var display = (StackPanel)((TabItem)connectionOptions.Items[1]).Content;
        display.Children.Add(LocalizedText.Bind(new Label { Target = height, Padding = new Thickness(0, 8, 0, 4) }, "Content", "Devices.Resolution"));
        display.Children.Add(height);

        connect.Visibility = Visibility.Collapsed;
        connect.IsDefault = false;
        var buttons = (StackPanel)connect.Parent;
        var save = LocalizedText.Bind(new Button(), "Content", "Devices.Save");
        var saveConnect = LocalizedText.Bind(new Button { Style = (Style)FindResource("ConnectAction") }, "Content", "Devices.SaveConnect");
        buttons.Children.Insert(1, save);
        buttons.Children.Insert(2, saveConnect);
        cancelConnection.IsCancel = true;
        save.IsDefault = true;
        ComputerEdit? result = null;
        void Commit(bool start)
        {
            string title = name.Text.Trim();
            if (title.Length == 0)
            {
                LocalizedText.Bind(status, "Text", "Devices.NameRequired");
                name.Focus();
                return;
            }
            ConnectionEndpoint? endpoint = null;
            if (relayTarget is null && (!int.TryParse(port.Text, out int tcpPort) ||
                !ConnectionHistory.TryEndpoint(host.Text.Trim(), tcpPort, out endpoint)))
            {
                LocalizedText.Bind(status, "Text", "Ui.ConnectionLifecycle.Text461");
                return;
            }
            string user = loginName.Text.Trim(), password = token.Password;
            if ((user.Length > 0 && !PasswordVerifier.ValidUserName(user)) ||
                (password.Length > 0 && (!PasswordVerifier.ValidUserName(user) || !PasswordVerifier.ValidPasswordLength(password.Length))))
            {
                LocalizedText.Bind(status, "Text", "Ui.ConnectionLifecycle.Text462", PasswordVerifier.MinimumPasswordLength, PasswordVerifier.MaximumPasswordLength);
                return;
            }
            SavePreferences();
            int limit = height.SelectedValue is int pixels ? pixels : 0;
            var record = new SavedComputer(device?.Id ?? Guid.NewGuid(), title, endpoint, relayTarget, user,
                preferences with { LoginNames = [], VideoMaximumHeight = limit == 0 ? null : limit }, null,
                device?.Favorite ?? false, device?.CreatedAt ?? DateTimeOffset.UtcNow, device?.LastConnectedAt);
            result = new(record, password, rememberCredentials.IsChecked == true, start,
                pendingTrustReset == record.TrustKey ? pendingTrustReset : null);
            DialogResult = true;
        }
        save.Click += (_, _) => Commit(false);
        saveConnect.Click += (_, _) => Commit(true);
        Loaded += (_, _) => name.Focus();
        ShowDialog();
        token.Clear();
        return result;
    }

    internal async Task StartComputer(SavedComputer device, ViewerCredential credential, Action retry, Action edit)
    {
        managedSession = true;
        managedName = device.Name;
        ApplyComputer(device);
        appliedDevicePreferences = preferences;
        SizeToContent = SizeToContent.Manual;
        Height = MinHeight = 300;
        ShowConnectedView(false);
        LocalizedText.Bind(status, "Text", "Viewer.StatusConnecting");
        optionsButton.Visibility = connect.Visibility = Visibility.Collapsed;
        var buttons = (StackPanel)connect.Parent;
        var tryAgain = LocalizedText.Bind(new Button { Visibility = Visibility.Collapsed }, "Content", "Devices.Retry");
        var change = LocalizedText.Bind(new Button { Visibility = Visibility.Collapsed }, "Content", "Devices.Edit");
        buttons.Children.Insert(0, tryAgain);
        buttons.Children.Insert(1, change);
        tryAgain.Click += (_, _) => retry();
        change.Click += (_, _) => edit();

        var network = preferences.Network switch { 1 => NetworkMode.Tcp, 2 => NetworkMode.Udp, _ => NetworkMode.Auto };
        if (preferences.RgbLossless || preferences.H264444) network = NetworkMode.Tcp;
        else if (device.Relay is not null && network != NetworkMode.Tcp) network = NetworkMode.Auto;

        var target = new ConnectionTarget(device.Endpoint?.Address ?? device.Relay!.DeviceId,
            device.Endpoint?.Port ?? 48200, false, PasswordLoginSettings.ReadServerPin(device.TrustKey) ?? "",
            credential.Password, RequestedFeatures(), preferences.FullScreen, Network: network, FullControl: true,
            UserName: credential.UserName, Relay: device.Relay, RgbLossless: preferences.RgbLossless, H264444: preferences.H264444);

        Show();
        await RunConnection(target);
        if (CurrentPhase == ConnectionPhase.Failed)
        {
            tryAgain.Visibility = change.Visibility = Visibility.Visible;
            LocalizedText.Bind(cancelConnection, "Content", "Devices.Close");
        }
    }
}
