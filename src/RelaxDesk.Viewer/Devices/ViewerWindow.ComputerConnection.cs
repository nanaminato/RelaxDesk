using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;
using RelaxDesk.Viewer.Devices;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private readonly bool _managedComputer;
    private bool _managedSession;
    private string? _managedName, _pendingTrustReset;
    private Action? _editorEndpointChanged;
    private ViewerPreferences? _appliedDevicePreferences;
    internal Action<ViewerPreferences, ViewerPreferences>? ManagedPreferencesChanged { get; set; }
    internal Action<string>? ManagedConnected { get; set; }
    internal Action<string, string>? ManagedDisplayChanged { get; set; }
    private string _managedSessionFingerprint = "";
    internal Action<ConnectionPhase>? ManagedPhaseChanged { get; set; }
    internal Action<DecodedMedia>? ThumbnailFrame { get; set; }
    internal string ConnectionMessage => status.Text;
    internal ConnectionPhase CurrentPhase => _connectionPhase;

    private void ApplyComputer(SavedComputer device)
    {
        _rememberedDisplay = device.PreferredDisplay;
        _preferences = device.Preferences;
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
            _preferences = defaults;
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
            _pendingTrustReset = null;
            resetPin.IsEnabled = true;
        }
        _editorEndpointChanged = EndpointChanged;
        host.TextChanged += (_, _) => EndpointChanged();
        port.TextChanged += (_, _) => EndpointChanged();

        var name = new TextBox { MaxLength = 96, Text = device?.Name ?? "" };
        var additionalAddresses = new TextBox
        {
            MaxLength = DirectEndpointList.MaximumTextLength, AcceptsReturn = true, MinLines = 2, MaxLines = 4,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = string.Join(Environment.NewLine, device?.AdditionalEndpoints ?? [])
        };
        var path = new ComboBox { SelectedValuePath = "Tag" };
        path.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = ConnectionPathPreference.Automatic }, "Content", "Common.Automatic"));
        path.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = ConnectionPathPreference.DirectOnly }, "Content", "Devices.DirectOnly"));
        path.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = ConnectionPathPreference.RelayOnly }, "Content", "Devices.RelayOnly"));
        path.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = ConnectionPathPreference.SpecifiedDirect }, "Content", "Devices.SpecifiedDirect"));
        path.SelectedValue = device?.PathPreference ?? ConnectionPathPreference.Automatic;
        var requiredAddress = new TextBox
        {
            MaxLength = 264, Text = device?.RequiredDirectEndpoint?.ToString() ?? ""
        };

        var aliases = (device?.AdditionalDirectoryAliases ?? []).ToList();
        ConfigureComputerEditor(device, name, additionalAddresses, path, requiredAddress, directories ?? [], rememberDirectory, aliases);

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
                LocalizedText.Bind<TextBlock>(status, "Text", "Devices.NameRequired");
                connectionOptions.SelectedIndex = 0;
                name.Focus();
                return;
            }
            ConnectionEndpoint? endpoint = null;
            if (_relayTarget is null && (!int.TryParse((string?)port.Text, out int tcpPort) ||
                !ConnectionHistory.TryEndpoint(host.Text.Trim(), tcpPort, out endpoint)))
            {
                connectionOptions.SelectedIndex = 0;
                LocalizedText.Bind<TextBlock>(status, "Text", "Ui.ConnectionLifecycle.Text461");
                return;
            }
            string user = loginName.Text.Trim(), password = token.Password;
            if ((user.Length > 0 && !PasswordVerifier.ValidUserName(user)) ||
                (password.Length > 0 && (!PasswordVerifier.ValidUserName(user) || !PasswordVerifier.ValidPasswordLength(password.Length))))
            {
                LocalizedText.Bind<TextBlock>(status, "Text", "Ui.ConnectionLifecycle.Text462", PasswordVerifier.MinimumPasswordLength, PasswordVerifier.MaximumPasswordLength);
                return;
            }
            SavePreferences();
            if (!DirectEndpointList.TryParse(additionalAddresses.Text, endpoint, out var additional))
            {
                connectionOptions.SelectedIndex = 0;
                LocalizedText.Bind<TextBlock>(status, "Text", "Devices.AdditionalAddressesInvalid");
                additionalAddresses.Focus();
                return;
            }
            var pathPreference = (ConnectionPathPreference)path.SelectedValue;
            ConnectionEndpoint? required = null;
            switch (pathPreference)
            {
                case ConnectionPathPreference.SpecifiedDirect when
                    !DirectEndpointList.TryParseSingle(requiredAddress.Text, out required):
                    connectionOptions.SelectedIndex = 0;
                    LocalizedText.Bind<TextBlock>(status, "Text", "Devices.RequiredEndpointInvalid");
                    requiredAddress.Focus();
                    return;
                case ConnectionPathPreference.RelayOnly when _relayTarget is null:
                    connectionOptions.SelectedIndex = 0;
                    LocalizedText.Bind<TextBlock>(status, "Text", "Devices.RequiredPathUnavailable");
                    path.Focus();
                    return;
            }

            var record = new SavedComputer(device?.Id ?? Guid.NewGuid(), title, endpoint, _relayTarget, user,
                _preferences with { LoginNames = [] }, null,
                device?.Favorite ?? false, device?.CreatedAt ?? DateTimeOffset.UtcNow, device?.LastConnectedAt)
                { AdditionalEndpoints = additional.Length == 0 ? null : additional,
                    PathPreference = pathPreference, RequiredDirectEndpoint = required };
            if (device is not null && device.Endpoint == endpoint && device.Relay == _relayTarget && _pendingTrustReset is null)
                record = record with
                {
                    AdditionalDirectoryAliases = aliases.Count == 0 ? null : aliases.ToArray(),
                    VerifiedHostFingerprint = device.VerifiedHostFingerprint,
                    PreferredDisplay = device.PreferredDisplay
                };
            result = new(record, password, rememberCredentials.IsChecked == true, start,
                _pendingTrustReset == record.TrustKey ? _pendingTrustReset : null);
            DialogResult = true;
        }
        save.Click += (_, _) => Commit(false);
        saveConnect.Click += (_, _) => Commit(true);
        Loaded += (_, _) => name.Focus();
        ShowDialog();
        token.Clear();
        return result;
    }

    private void ConfigureComputerEditor(SavedComputer? device, TextBox name, TextBox additionalAddresses,
        ComboBox path, TextBox requiredAddress,
        IReadOnlyList<DeviceDirectorySettings> directories, Func<DeviceDirectorySettings, Task>? rememberDirectory,
        List<DeviceRelayTarget> aliases)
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
        form.Children.Add(Field(additionalAddresses, "Devices.AdditionalAddresses"));
        if (device?.VerifiedHostFingerprint is { } verified &&
            ApprovedDirectPathCache.Desktop.Find(device.Id, verified) is { } discovered)
        {
            var observed = new TextBlock { Foreground = Brushes.SlateGray, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10) };
            LocalizedText.Bind(observed, "Text", "Devices.RecentDirectAddress", discovered.ToString());
            form.Children.Add(observed);
        }
        form.Children.Add(Field(path, "Devices.PathPreference"));
        var requiredAddressField = Field(requiredAddress, "Devices.RequiredEndpoint");
        form.Children.Add(requiredAddressField);
        void UpdateRequiredAddress() => requiredAddressField.Visibility =
            path.SelectedValue is ConnectionPathPreference.SpecifiedDirect ? Visibility.Visible : Visibility.Collapsed;
        path.SelectionChanged += (_, _) => UpdateRequiredAddress();
        UpdateRequiredAddress();
        form.Children.Add(credentialPanel);

        var choices = directories.ToList();
        var draftDirectory = _relayTarget?.Directory;
        if (device?.VerifiedHostFingerprint is { } pin)
        {
            var list = new ListBox { MaxHeight = 104 };
            var noAliases = LocalizedText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap }, "Text", "Devices.NoDirectoryAliases");
            noAliases.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
            var addAlias = LocalizedText.Bind(new Button(), "Content", "Devices.AddDirectoryAlias");
            var removeAlias = LocalizedText.Bind(new Button(), "Content", "Devices.RemoveDirectoryAlias");
            var aliasButtons = new WrapPanel();
            aliasButtons.Children.Add(addAlias);
            aliasButtons.Children.Add(removeAlias);
            var aliasField = Field(list, "Devices.DirectoryAliases");
            aliasField.Children.Add(noAliases);
            form.Children.Add(aliasField);
            form.Children.Add(aliasButtons);
            void RefreshAliases()
            {
                list.ItemsSource = aliases.Select(alias => $"{alias.DeviceId} · {alias.Directory.Origin.AbsoluteUri} · {alias.Directory.ServerId:D}").ToArray();
                list.Visibility = aliases.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                noAliases.Visibility = aliases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                addAlias.IsEnabled = aliases.Count < 15;
                removeAlias.IsEnabled = false;
            }
            RefreshAliases();
            list.SelectionChanged += (_, _) => removeAlias.IsEnabled = list.SelectedIndex >= 0;
            removeAlias.Click += (_, _) =>
            {
                if (list.SelectedIndex < 0) return;
                aliases.RemoveAt(list.SelectedIndex);
                RefreshAliases();
            };
            addAlias.Click += (_, _) =>
            {
                new DeviceDirectoryWindow(this, _ => { }, draftDirectory, viewer: true, selected: alias =>
                {
                    if (!alias.MatchesFingerprint(pin))
                    {
                        LocalizedText.Bind<TextBlock>(status, "Text", "Devices.DirectoryAliasMismatch");
                        return;
                    }
                    var key = (alias.Directory.Origin, alias.Directory.ServerId, alias.DeviceId);
                    if (aliases.Count >= 15 || (_relayTarget is { } primary &&
                        key == (primary.Directory.Origin, primary.Directory.ServerId, primary.DeviceId)) ||
                        aliases.Any(existing => key == (existing.Directory.Origin, existing.Directory.ServerId, existing.DeviceId))) return;
                    aliases.Add(alias);
                    RefreshAliases();
                }, knownServers: choices.ToArray()).ShowDialog();
            };
        }
        void UpdateRoute()
        {
            direct.Visibility = _relayTarget is null ? Visibility.Visible : Visibility.Collapsed;
            useDirect.Visibility = summary.Visibility = _relayTarget is null ? Visibility.Collapsed : Visibility.Visible;
            if (_relayTarget is { } target)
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
                if (target != _relayTarget) SetRelayTarget(target);
                UpdateRoute();
            }, knownServers: choices.ToArray(), rememberServer: async server =>
            {
                if (rememberDirectory is not null) await rememberDirectory(server);
                choices.RemoveAll(item => item.Origin == server.Origin && item.ServerId == server.ServerId);
                choices.Insert(0, server);
            }, currentDeviceId: _relayTarget?.DeviceId).ShowDialog();
        };
        useDirect.Click += (_, _) =>
        {
            SetRelayTarget(null);
            UpdateRoute();
        };

        display.Children.Add(Field(experiencePreset, "Viewer.ExperiencePreset"));
        display.Children.Add(Pair(Field(pictureMode, "Viewer.PictureMode"), Field(videoMaximumHeight, "Devices.Resolution"), new GridLength(1, GridUnitType.Star)));
        display.Children.Add(Pair(Field(videoFrameRate, "Viewer.FrameRateLimit"), Field(videoBitrate, "Viewer.VideoBitrate"), new GridLength(1, GridUnitType.Star)));
        Move(autoConnectionQuality, display);
        display.Children.Add(Field(automaticQualityPreference, "Viewer.AutomaticQualityPreference"));
        Move(automaticResolutionReduction, display);
        Move(startFullScreen, display);
        Move(gpuRendering, display);
        display.Children.Add(Field(videoEncoderPreference, "Viewer.EncoderPreference"));
        Move(verticalSync, display);
        display.Children.Add(Field(videoScalingFilter, "Viewer.ScalingFilter"));
        display.Children.Add(Field(windowsShortcuts, "Viewer.WindowsShortcuts"));
        display.Children.Add(Field(videoDecodeMode, "Viewer.DecodeMode"));
        advanced.Children.Add(Pair(Field(videoRateControl, "Viewer.VideoRateControl"), Field(videoQualityQp, "Viewer.VideoQualityQp"), new GridLength(1, GridUnitType.Star)));
        advanced.Children.Add(Field(videoGopSeconds, "Viewer.VideoGop"));
        advanced.Children.Add(Pair(Field(networkMode, "Viewer.MediaTransport"), Field(fileRateLimit, "Viewer.FileRateLimit"), new GridLength(1, GridUnitType.Star)));
        Move(resetPin, advanced);
        displayTab.Content = display;
        advancedTab.Content = advanced;
        LocalizedText.Bind<TabItem>(generalTab, "Header", "Devices.ConnectionTab");
    }

    internal async Task StartComputer(SavedComputer device, ViewerCredential credential, Action retry, Action edit)
    {
        _managedSession = true;
        _managedName = device.Name;
        ApplyComputer(device);
        _appliedDevicePreferences = _preferences;
        SizeToContent = SizeToContent.Manual;
        Height = MinHeight = 300;
        ShowConnectedView(false);
        LocalizedText.Bind<TextBlock>(status, "Text", "Viewer.StatusConnecting");
        optionsButton.Visibility = connect.Visibility = Visibility.Collapsed;
        var buttons = (StackPanel)connect.Parent;
        var tryAgain = LocalizedText.Bind(new Button { Visibility = Visibility.Collapsed }, "Content", "Devices.Retry");
        var change = LocalizedText.Bind(new Button { Visibility = Visibility.Collapsed }, "Content", "Devices.Edit");
        buttons.Children.Insert(0, tryAgain);
        buttons.Children.Insert(1, change);
        tryAgain.Click += (_, _) => retry();
        change.Click += (_, _) => edit();

        var network = _preferences.Network switch { 1 => NetworkMode.Tcp, 2 => NetworkMode.Udp, _ => NetworkMode.Auto };
        var aliases = device.AdditionalDirectoryAliases ?? [];
        var relay = device.Relay ?? (device.PathPreference == ConnectionPathPreference.Automatic ? aliases.FirstOrDefault() : null);
        var directEndpoints = device.AdditionalEndpoints;
        if (device.Endpoint is { } primary && relay is not null)
            directEndpoints = [primary, .. directEndpoints ?? []];
        if (_preferences.RgbLossless || _preferences.H264444) network = NetworkMode.Tcp;
        else if (relay is not null && network != NetworkMode.Tcp) network = NetworkMode.Auto;

        var target = new ConnectionTarget(device.Endpoint?.Address ?? device.Relay!.DeviceId,
            device.Endpoint?.Port ?? 48200, false,
            device.VerifiedHostFingerprint ?? PasswordLoginSettings.ReadServerPin(device.TrustKey) ?? "",
            credential.Password, RequestedFeatures(), _preferences.FullScreen, Network: network, FullControl: true,
            UserName: credential.UserName, Relay: relay, RgbLossless: _preferences.RgbLossless, H264444: _preferences.H264444,
            AdditionalDirectEndpoints: directEndpoints, DeviceProfileId: device.Id, PathPreference: device.PathPreference,
            RequiredDirectEndpoint: device.RequiredDirectEndpoint, DirectoryAliases: aliases);

        Show();
        await RunConnection(target);
        if (CurrentPhase == ConnectionPhase.Failed)
        {
            tryAgain.Visibility = change.Visibility = Visibility.Visible;
            LocalizedText.Bind<Button>(cancelConnection, "Content", "Devices.Close");
        }
    }
}
