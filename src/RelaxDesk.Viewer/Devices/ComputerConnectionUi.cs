using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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

    internal ComputerEdit? EditComputer(Window owner, SavedComputer? device, ViewerCredential? credential, ViewerPreferences defaults,
        IReadOnlyList<DeviceDirectorySettings>? directories = null, Func<DeviceDirectorySettings, Task>? rememberDirectory = null)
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

        var height = new ComboBox { SelectedValuePath = "Tag", Margin = new Thickness(0, 0, 0, 10) };
        height.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = 0 }, "Content", "Common.Automatic"));
        foreach (int pixels in new[] { 720, 1080, 1440, 2160 })
            height.Items.Add(new ComboBoxItem { Content = $"{pixels}p", Tag = pixels });
        height.SelectedValue = preferences.VideoMaximumHeight ?? 0;
        ConfigureComputerEditor(device, name, height, directories ?? [], rememberDirectory);

        connect.Visibility = Visibility.Collapsed;
        connect.IsDefault = false;
        var buttons = (StackPanel)connect.Parent;
        var save = LocalizedText.Bind(new Button(), "Content", "Devices.Save");
        var saveConnect = LocalizedText.Bind(new Button { Style = (Style)FindResource("ConnectAction") }, "Content", "Devices.SaveConnect");
        buttons.Children.Add(save);
        buttons.Children.Add(saveConnect);
        cancelConnection.IsCancel = true;
        save.IsDefault = true;
        ComputerEdit? result = null;
        void Commit(bool start)
        {
            string title = name.Text.Trim();
            if (title.Length == 0)
            {
                LocalizedText.Bind(status, "Text", "Devices.NameRequired");
                connectionOptions.SelectedIndex = 0;
                name.Focus();
                return;
            }
            ConnectionEndpoint? endpoint = null;
            if (relayTarget is null && (!int.TryParse(port.Text, out int tcpPort) ||
                !ConnectionHistory.TryEndpoint(host.Text.Trim(), tcpPort, out endpoint)))
            {
                connectionOptions.SelectedIndex = 0;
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

    void ConfigureComputerEditor(SavedComputer? device, TextBox name, ComboBox height,
        IReadOnlyList<DeviceDirectorySettings> directories, Func<DeviceDirectorySettings, Task>? rememberDirectory)
    {
        static void Move(UIElement element, Panel target)
        {
            if (LogicalTreeHelper.GetParent(element) is Panel parent) parent.Children.Remove(element);
            target.Children.Add(element);
        }

        static StackPanel Field(Control input, string label)
        {
            var field = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            field.Children.Add(LocalizedText.Bind(new Label { Target = input, Padding = new Thickness(0, 0, 0, 4) }, "Content", label));
            Move(input, field);
            return field;
        }

        static Grid Pair(UIElement first, UIElement second, GridLength secondWidth)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = secondWidth });
            row.Children.Add(first);
            Grid.SetColumn(second, 2);
            row.Children.Add(second);
            return row;
        }

        openDirectory.Visibility = optionsButton.Visibility = Visibility.Collapsed;
        var titleArea = ((Grid)windowToolbar.Child).Children.OfType<StackPanel>().Single();
        var titles = titleArea.Children.OfType<TextBlock>().ToArray();
        LocalizedText.Bind(titles[0], "Text", device is null ? "Devices.Add" : "Devices.Edit");
        titles[1].Text = device?.Name ?? "";
        titles[1].Visibility = device is null ? Visibility.Collapsed : Visibility.Visible;
        titles[1].TextTrimming = TextTrimming.CharacterEllipsis;

        SetOptionsExpanded(true);
        Width = 624;
        Height = Math.Min(610, SystemParameters.WorkArea.Height);
        var form = signInForm;
        var displayTab = (TabItem)connectionOptions.Items[1];
        var advancedTab = (TabItem)connectionOptions.Items[2];
        var display = new StackPanel { Margin = new Thickness(16, 13, 16, 10) };
        var advanced = new StackPanel { Margin = display.Margin };

        var direct = Pair(Field(host, "Devices.HostAddress"), Field(port, "Common.Port"), new GridLength(106));
        var credentials = new StackPanel { Margin = new Thickness(3, 8, 3, 4) };
        credentials.Children.Add(Pair(Field(loginName, "Viewer.UserName"), Field(token, "Viewer.Password"), new GridLength(1, GridUnitType.Star)));
        rememberCredentials.Margin = new Thickness(0, 0, 0, 4);
        Move(rememberCredentials, credentials);
        var credentialPanel = LocalizedText.Bind(new Expander
        {
            Content = credentials, Margin = new Thickness(0, 12, 0, 0)
        }, "Header", "Devices.Credentials");
        token.MaxLength = PasswordVerifier.MaximumPasswordLength;
        var chooseDirectory = LocalizedText.Bind(new Button(), "Content", "Directory.ConfigureServer");
        var useDirect = LocalizedText.Bind(new Button(), "Content", "Directory.UseDirect");
        var routeButtons = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        routeButtons.Children.Add(chooseDirectory);
        routeButtons.Children.Add(useDirect);
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.SlateGray };

        form.Children.Clear();
        form.Children.Add(Field(name, "Devices.Name"));
        form.Children.Add(routeButtons);
        form.Children.Add(direct);
        form.Children.Add(summary);
        form.Children.Add(credentialPanel);

        var choices = directories.ToList();
        var draftDirectory = relayTarget?.Directory;
        void UpdateRoute()
        {
            direct.Visibility = relayTarget is null ? Visibility.Visible : Visibility.Collapsed;
            useDirect.Visibility = summary.Visibility = relayTarget is null ? Visibility.Collapsed : Visibility.Visible;
            if (relayTarget is { } target)
                LocalizedText.Bind(summary, "Text", "Directory.RouteSummary", target.DeviceId,
                    target.Directory.Origin.AbsoluteUri, target.Directory.ServerId.ToString("D"));
        }
        UpdateRoute();
        chooseDirectory.Click += (_, _) =>
        {
            new DeviceDirectoryWindow(this, _ => { }, draftDirectory, viewer: true,
                saved: server => draftDirectory = server, selected: target =>
            {
                draftDirectory = target.Directory;
                if (target != relayTarget) SetRelayTarget(target);
                UpdateRoute();
            }, knownServers: choices.ToArray(), rememberServer: async server =>
            {
                if (rememberDirectory is not null) await rememberDirectory(server);
                choices.RemoveAll(item => item.Origin == server.Origin && item.ServerId == server.ServerId);
                choices.Insert(0, server);
            }, currentDeviceId: relayTarget?.DeviceId).ShowDialog();
        };
        useDirect.Click += (_, _) =>
        {
            SetRelayTarget(null);
            UpdateRoute();
        };

        display.Children.Add(Pair(Field(pictureMode, "Viewer.PictureMode"), Field(height, "Devices.Resolution"), new GridLength(1, GridUnitType.Star)));
        display.Children.Add(Pair(Field(videoFrameRate, "Viewer.FrameRateLimit"), Field(videoBitrate, "Viewer.VideoBitrate"), new GridLength(1, GridUnitType.Star)));
        Move(autoConnectionQuality, display);
        Move(startFullScreen, display);
        Move(gpuRendering, display);
        advanced.Children.Add(Pair(Field(networkMode, "Viewer.MediaTransport"), Field(fileRateLimit, "Viewer.FileRateLimit"), new GridLength(1, GridUnitType.Star)));
        Move(resetPin, advanced);
        displayTab.Content = display;
        advancedTab.Content = advanced;
        LocalizedText.Bind(generalTab, "Header", "Devices.ConnectionTab");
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
