using RelaxDesk.SharedUI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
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
    internal Action<DecodedMedia>? ManualThumbnailFrame { get; set; }
    internal ThumbnailSourceMode ThumbnailMode { get; set; } = ThumbnailSourceMode.Off;
    internal string? KnownWallpaperSha256 { get; set; }
    internal Action<byte[], string>? WallpaperThumbnailReceived { get; set; }
    internal int _captureManualThumbnailPending;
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
        else
        {
            host.Clear();
            port.Text = "48200";
        }
        SetRelayTarget(device.Relay);
        loginName.Text = device.UserName;
    }

    internal ComputerEdit? EditComputer(Window owner, SavedComputer? device, ViewerCredential? credential, ViewerPreferences defaults,
        IReadOnlyList<DeviceDirectorySettings>? directories = null, Func<DeviceDirectorySettings, Task>? rememberDirectory = null,
        Func<Window, IReadOnlyList<DeviceDirectorySettings>>? manageDirectories = null)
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
        var family = new ComboBox { SelectedValuePath = "Tag" };
        foreach (var option in Enum.GetValues<AddressFamilyPreference>())
            family.Items.Add(LocalizedText.Bind(new ComboBoxItem { Tag = option }, "Content", "Devices." + option));
        family.SelectedValue = device?.AddressPreference ?? AddressFamilyPreference.PreferIPv6;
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
        ConfigureComputerEditor(device, name, additionalAddresses, path, family, requiredAddress,
            directories ?? [], rememberDirectory, manageDirectories, aliases);

        connect.Visibility = Visibility.Collapsed;
        connect.IsDefault = false;
        var buttons = (Panel)connect.Parent;
        var save = LocalizedText.Bind(new Button { MinWidth = 82 }, "Content", "Devices.Save");
        var saveConnect = LocalizedText.Bind(new Button { Style = (Style)FindResource("ConnectAction") }, "Content", "Devices.SaveConnect");
        if (buttons.Parent is DockPanel footer) footer.Margin = new Thickness(24, 14, 24, 8);
        cancelConnection.Margin = save.Margin = new Thickness(0, 0, 8, 0);
        saveConnect.Margin = new Thickness(0);
        saveConnect.MinWidth = 99;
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
            string hostText = host.Text.Trim();
            if (!TryComputerEndpoint(_relayTarget, hostText, port.Text, out var endpoint))
            {
                connectionOptions.SelectedIndex = 0;
                LocalizedText.Bind<TextBlock>(status, "Text", hostText.Length == 0
                    ? "Directory.ChooseConnectionMethod" : "Ui.ConnectionLifecycle.Text461");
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
            var addressPreference = (AddressFamilyPreference)family.SelectedValue;
            ConnectionEndpoint? required = null;
            switch (pathPreference)
            {
                case ConnectionPathPreference.SpecifiedDirect when
                    !DirectEndpointList.TryParseSingle(requiredAddress.Text, out required) ||
                    System.Net.IPAddress.TryParse(required?.Address, out var ip) && !addressPreference.Allows(ip):
                    connectionOptions.SelectedIndex = 0;
                    LocalizedText.Bind<TextBlock>(status, "Text",
                        required is null ? "Devices.RequiredEndpointInvalid" : "Devices.FamilyInvalid");
                    requiredAddress.Focus();
                    return;
                case ConnectionPathPreference.RelayOnly when _relayTarget is null:
                    connectionOptions.SelectedIndex = 0;
                    LocalizedText.Bind<TextBlock>(status, "Text", "Devices.RequiredPathUnavailable");
                    path.Focus();
                    return;
                case ConnectionPathPreference.DirectOnly when endpoint is null && additional.Length == 0:
                    connectionOptions.SelectedIndex = 0;
                    LocalizedText.Bind<TextBlock>(status, "Text", "Devices.RequiredPathUnavailable");
                    path.Focus();
                    return;
            }

            var record = new SavedComputer(device?.Id ?? Guid.NewGuid(), title, endpoint, _relayTarget, user,
                _preferences with { LoginNames = [] }, null,
                device?.Favorite ?? false, device?.CreatedAt ?? DateTimeOffset.UtcNow, device?.LastConnectedAt)
                { AdditionalEndpoints = additional.Length == 0 ? null : additional,
                    AddressPreference = addressPreference, PathPreference = pathPreference, RequiredDirectEndpoint = required };
            if (device is not null && device.TrustKey == record.TrustKey &&
                device.Relay?.HostFingerprint == record.Relay?.HostFingerprint && _pendingTrustReset is null)
                record = record with
                {
                    AdditionalDirectoryAliases = aliases.Count == 0 ? null : aliases.ToArray(),
                    VerifiedHostFingerprint = device.VerifiedHostFingerprint,
                    PreferredDisplay = device.PreferredDisplay
                };
            if (device is not null && _pendingTrustReset is null && record.Relay is { } selectedRelay &&
                device.VerifiedHostFingerprint is { } verified && selectedRelay.MatchesFingerprint(verified))
                record = record with { VerifiedHostFingerprint = verified };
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

    internal static bool TryComputerEndpoint(DeviceRelayTarget? relay, string host, string port, out ConnectionEndpoint? endpoint)
    {
        endpoint = null;
        host = host.Trim();
        if (host.Length == 0) return relay is not null;
        return int.TryParse(port, out int tcpPort) && ConnectionHistory.TryEndpoint(host, tcpPort, out endpoint);
    }

    private void ConfigureComputerEditor(SavedComputer? device, TextBox name, TextBox additionalAddresses,
        ComboBox path, ComboBox family, TextBox requiredAddress,
        IReadOnlyList<DeviceDirectorySettings> directories, Func<DeviceDirectorySettings, Task>? rememberDirectory,
        Func<Window, IReadOnlyList<DeviceDirectorySettings>>? manageDirectories, List<DeviceRelayTarget> aliases)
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
        windowToolbar.Height = 66;
        var header = (Grid)windowToolbar.Child;
        header.ColumnDefinitions[0].Width = new GridLength(46);
        var logo = header.Children.OfType<Image>().Single();
        logo.Width = logo.Height = 34;
        titles[0].FontSize = 20;
        titles[1].Text = device?.Name ?? "";
        titles[1].Visibility = device is null ? Visibility.Collapsed : Visibility.Visible;
        titles[1].TextTrimming = TextTrimming.CharacterEllipsis;

        SetOptionsExpanded(true);
        connectionCard.MaxWidth = 760;
        Width = 624;
        Height = Math.Min(680, SystemParameters.WorkArea.Height);
        var form = signInForm;
        form.Margin = new Thickness(16, 18, 16, 10);
        port.FontWeight = path.FontWeight = family.FontWeight = FontWeights.Normal;
        var displayTab = (TabItem)connectionOptions.Items[1];
        var advancedTab = (TabItem)connectionOptions.Items[2];
        var display = new StackPanel { Margin = new Thickness(16, 13, 16, 10) };
        var advanced = new StackPanel { Margin = display.Margin };

        var direct = Pair(Field(host, "Directory.DirectRouteTitle"), Field(port, "Common.Port"), new GridLength(106));
        var credentials = new StackPanel { Margin = new Thickness(3, 8, 3, 4) };
        credentials.Children.Add(Pair(Field(loginName, "Viewer.UserName"), Field(token, "Viewer.Password"), new GridLength(1, GridUnitType.Star)));
        rememberCredentials.Margin = new Thickness(0, 0, 0, 4);
        Move(rememberCredentials, credentials);
        var credentialPanel = LocalizedText.Bind(new Expander
        {
            Content = credentials, FontWeight = FontWeights.Normal, Margin = new Thickness(0, 4, 0, 0)
        }, "Header", "Devices.Credentials");
        token.MaxLength = PasswordVerifier.MaximumPasswordLength;
        var chooseDirectory = LocalizedText.Bind(new Button(), "Content", "Directory.ViewerEntry");
        var clearRelay = LocalizedText.Bind(new Button(), "Content", "Directory.ClearRelay");
        clearRelay.Margin = new Thickness(6, 0, 0, 0);
        var routeButtons = new WrapPanel();
        routeButtons.Children.Add(chooseDirectory);
        routeButtons.Children.Add(clearRelay);
        var connectionHint = LocalizedText.Bind(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 18, FontWeight = FontWeights.Normal,
            Margin = new Thickness(0, 0, 0, 10)
        }, "Text", "Directory.DualRouteHint");
        connectionHint.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        var relayTitle = LocalizedText.Bind(new TextBlock
        {
            FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
        }, nameof(TextBlock.Text), "Directory.RelayDevice");
        var relayHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(routeButtons, Dock.Right);
        relayHeader.Children.Add(routeButtons);
        relayHeader.Children.Add(relayTitle);
        var relayName = new TextBlock
        {
            FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 2)
        };
        var summary = new TextBlock { FontWeight = FontWeights.Normal, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 19 };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        var summaryBody = new StackPanel();
        summaryBody.Children.Add(relayName);
        summaryBody.Children.Add(summary);
        var summaryCard = new Border
        {
            Child = summaryBody, Padding = new Thickness(12, 10, 12, 10), CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 12)
        };
        summaryCard.SetResourceReference(Border.BackgroundProperty, "ControlSurface");
        summaryCard.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
        form.Children.Clear();
        var nameField = Field(name, "Devices.Name");
        nameField.Margin = new Thickness(0, 0, 0, 16);
        form.Children.Add(nameField);
        direct.Margin = new Thickness(0, 0, 0, 6);
        form.Children.Add(direct);
        var advancedRoutes = new StackPanel();
        advancedRoutes.Children.Add(Field(additionalAddresses, "Devices.AdditionalAddresses"));
        if (device?.VerifiedHostFingerprint is { } verified &&
            ApprovedDirectPathCache.Desktop.Find(device.Id, verified) is { } discovered)
        {
            var observed = new TextBlock { TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10) };
            observed.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
            LocalizedText.Bind(observed, "Text", "Devices.RecentDirectAddress", discovered.ToString());
            advancedRoutes.Children.Add(observed);
        }
        var pathField = Field(path, "Devices.PathPreference");
        var familyField = Field(family, "Devices.AddressPreference");
        pathField.Margin = familyField.Margin = new Thickness(0, 0, 0, 6);
        form.Children.Add(Pair(pathField, familyField, new GridLength(1, GridUnitType.Star)));
        var familyHelp = new TextBlock { FontWeight = FontWeights.Normal, TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 18 };
        familyHelp.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        form.Children.Add(familyHelp);
        var divider = new Border { Height = 1, Margin = new Thickness(0, 16, 0, 16) };
        divider.SetResourceReference(Border.BackgroundProperty, "CardBorder");
        form.Children.Add(divider);
        form.Children.Add(relayHeader);
        form.Children.Add(summaryCard);
        form.Children.Add(connectionHint);
        form.Children.Add(credentialPanel);
        var requiredAddressField = Field(requiredAddress, "Devices.RequiredEndpoint");
        advancedRoutes.Children.Add(requiredAddressField);
        var advancedRoutesPanel = LocalizedText.Bind(new Expander
        {
            Content = advancedRoutes, FontWeight = FontWeights.Normal, Margin = new Thickness(0, 18, 0, 0),
            IsExpanded = device is { PathPreference: not ConnectionPathPreference.Automatic } ||
                !string.IsNullOrWhiteSpace(additionalAddresses.Text)
        }, "Header", "Directory.AdvancedRoutes");
        form.Children.Add(advancedRoutesPanel);
        var relayOnlyChoice = path.Items.OfType<ComboBoxItem>().Single(item =>
            Equals(item.Tag, ConnectionPathPreference.RelayOnly));
        void UpdateRequiredAddress()
        {
            family.IsEnabled = path.SelectedValue is not ConnectionPathPreference.RelayOnly;
            LocalizedText.Bind(familyHelp, "Text", family.IsEnabled ? "Devices.AddressHelp" : "Devices.AddressRelay");
            bool specified = path.SelectedValue is ConnectionPathPreference.SpecifiedDirect;
            requiredAddressField.Visibility = specified ? Visibility.Visible : Visibility.Collapsed;
            if (specified) advancedRoutesPanel.IsExpanded = true;
        }
        path.SelectionChanged += (_, _) => UpdateRequiredAddress();
        UpdateRequiredAddress();

        var choices = directories.ToList();
        var draftDirectory = _relayTarget?.Directory;
        if (device?.VerifiedHostFingerprint is { } pin)
        {
            var list = new ListBox { MaxHeight = 104 };
            var addAlias = LocalizedText.Bind(new Button(), "Content", "Devices.AddDirectoryAlias");
            var removeAlias = LocalizedText.Bind(new Button(), "Content", "Devices.RemoveDirectoryAlias");
            var aliasButtons = new WrapPanel();
            aliasButtons.Children.Add(addAlias);
            aliasButtons.Children.Add(removeAlias);
            removeAlias.Margin = new Thickness(8, 0, 0, 0);
            var aliasHeader = new DockPanel { Margin = new Thickness(0, 8, 0, 6) };
            DockPanel.SetDock(aliasButtons, Dock.Right);
            aliasHeader.Children.Add(aliasButtons);
            aliasHeader.Children.Add(LocalizedText.Bind(new Label
            {
                Target = list, Padding = new Thickness(0), FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            }, "Content", "Devices.DirectoryAliases"));
            var aliasDivider = new Border { Height = 1 };
            aliasDivider.SetResourceReference(Border.BackgroundProperty, "CardBorder");
            advancedRoutes.Children.Add(aliasDivider);
            advancedRoutes.Children.Add(aliasHeader);
            advancedRoutes.Children.Add(list);
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            void RefreshAliases()
            {
                list.ItemsSource = aliases.Select(alias => new TextBlock
                {
                    Text = $"{alias.DeviceId} · {alias.Directory.Origin.AbsoluteUri}{Environment.NewLine}{alias.Directory.ServerId:D}",
                    TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 18
                }).ToArray();
                removeAlias.Visibility = list.Visibility = aliases.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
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
                }, knownServers: choices.ToArray(), accessStatus: DirectoryAccess.StatusAsync).ShowDialog();
            };
        }
        void UpdateRoute()
        {
            relayOnlyChoice.IsEnabled = _relayTarget is not null;
            summaryCard.Visibility = _relayTarget is null ? Visibility.Collapsed : Visibility.Visible;
            clearRelay.Visibility = _relayTarget is null ? Visibility.Collapsed : Visibility.Visible;
            if (_relayTarget is { } target)
            {
                relayName.Text = target.Directory.DisplayName?.Trim() ?? "";
                relayName.Visibility = relayName.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                LocalizedText.Bind(summary, "Text", "Directory.RouteSummary", target.DeviceId,
                    target.Directory.Origin.AbsoluteUri, target.Directory.ServerId.ToString("D"));
            }
        }
        UpdateRoute();
        chooseDirectory.Click += (_, _) =>
        {
            if (choices.Count == 0 && draftDirectory is null && manageDirectories is not null)
            {
                choices = manageDirectories(this).ToList();
                if (choices.Count == 0) return;
            }
            while (true)
            {
                var picker = new DeviceDirectoryWindow(this, _ => { }, draftDirectory, viewer: true,
                    saved: server => draftDirectory = server, selected: target =>
                {
                    bool changed = target != _relayTarget;
                    draftDirectory = target.Directory;
                    if (changed) SetRelayTarget(target);
                    if (name.Text.Trim().Length == 0) name.Text = target.DeviceId;
                    UpdateRoute();
                }, knownServers: choices.ToArray(), rememberServer: async server =>
                {
                    if (rememberDirectory is not null) await rememberDirectory(server);
                    choices.RemoveAll(item => DeviceDirectoryCatalog.Same(item, server));
                    choices.Insert(0, server);
                }, currentDeviceId: _relayTarget?.DeviceId, accessStatus: DirectoryAccess.StatusAsync,
                    manageServers: manageDirectories is not null);
                picker.ShowDialog();
                if (!picker.ManageServersRequested || manageDirectories is null) break;
                choices = manageDirectories(this).ToList();
                // Do not resurrect a removed server from the previous picker draft.
                if (draftDirectory is { } previousDraft)
                    draftDirectory = choices.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, previousDraft));
                if (_relayTarget is { } current && choices.FirstOrDefault(
                    item => DeviceDirectoryCatalog.Same(item, current.Directory)) is { } updated)
                    _relayTarget = current with { Directory = updated };
                for (int i = 0; i < aliases.Count; i++)
                {
                    var alias = aliases[i];
                    if (choices.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, alias.Directory)) is { } updatedAlias)
                        aliases[i] = alias with { Directory = updatedAlias };
                }
                UpdateRoute();
            }
        };
        clearRelay.Click += (_, _) =>
        {
            if (_relayTarget is null) return;
            SetRelayTarget(null);
            if (path.SelectedValue is ConnectionPathPreference.RelayOnly)
                path.SelectedValue = ConnectionPathPreference.Automatic;
            UpdateRoute();
            host.Focus();
        };

        display.Children.Add(Field(experiencePreset, "Viewer.ExperiencePreset"));
        display.Children.Add(Pair(Field(pictureMode, "Viewer.PictureMode"), Field(videoMaximumHeight, "Devices.Resolution"), new GridLength(1, GridUnitType.Star)));
        _autoCodecPriorityContainer = Field(autoCodecPriority, "Viewer.AutoCodecPriority");
        display.Children.Add(_autoCodecPriorityContainer);
        _chromaBackendContainer = Field(chromaBackend, "Viewer.ChromaBackend");
        display.Children.Add(_chromaBackendContainer);
        display.Children.Add(Pair(Field(videoFrameRate, "Viewer.FrameRateLimit"), Field(videoBitrate, "Viewer.VideoBitrate"), new GridLength(1, GridUnitType.Star)));
        Move(autoConnectionQuality, display);
        display.Children.Add(Field(automaticQualityPreference, "Viewer.AutomaticQualityPreference"));
        Move(automaticResolutionReduction, display);
        Move(networkRecommendations, display);
        Move(startFullScreen, display);
        Move(gpuRendering, display);
        _encoderPreferenceContainer = Field(videoEncoderPreference, "Viewer.EncoderPreference");
        display.Children.Add(_encoderPreferenceContainer);
        UpdatePictureModeFieldVisibility();
        Move(verticalSync, display);
        display.Children.Add(Field(videoScalingFilter, "Viewer.ScalingFilter"));
        display.Children.Add(Field(windowsShortcuts, "Viewer.WindowsShortcuts"));
        display.Children.Add(Field(videoDecodeMode, "Viewer.DecodeMode"));
        advanced.Children.Add(Pair(Field(videoRateControl, "Viewer.VideoRateControl"), Field(videoQualityQp, "Viewer.VideoQualityQp"), new GridLength(1, GridUnitType.Star)));
        advanced.Children.Add(Field(videoGopSeconds, "Viewer.VideoGop"));
        Move(qsvIntraRefresh, advanced);
        advanced.Children.Add(Field(audioQuality, "Viewer.AudioQuality"));
        advanced.Children.Add(Pair(Field(networkMode, "Viewer.MediaTransport"), Field(fileRateLimit, "Viewer.FileRateLimit"), new GridLength(1, GridUnitType.Star)));
        Move(adaptiveVideoReorder, advanced);
        advanced.Children.Add(Field(predictionParityBudget, "Viewer.PredictionParityBudget"));
        advanced.Children.Add(Field(clipboardFileLimit, "Viewer.ClipboardFileLimit"));
        Move(resetPin, advanced);
        displayTab.Content = display;
        advancedTab.Content = advanced;
        LocalizedText.Bind<TabItem>(generalTab, "Header", "Devices.ConnectionTab");
    }

    internal async Task StartComputer(SavedComputer device, ViewerCredential credential, Action retry, Action edit,
        ImageSource? previewThumbnail = null)
    {
        _managedSession = true;
        _managedName = device.Name;
        ApplyComputer(device);
        _appliedDevicePreferences = _preferences;
        SizeToContent = SizeToContent.Manual;
        Height = MinHeight = 360;
        managedHeroTitle.Text = device.Name;
        managedHeroEndpoint.Text = device.Endpoint?.ToString() ?? device.Relay?.DeviceId ?? "";
        ApplyManagedBackdrop(previewThumbnail);
        statusRow.Visibility = Visibility.Collapsed;
        disconnect.Visibility = Visibility.Collapsed;
        ShowConnectedView(false);
        FluentMotion.PlayPopIn(managedHeroCard, fromScale: 0.94, durationMs: 200);
        LocalizedText.Bind<TextBlock>(status, "Text", "Viewer.StatusConnecting");
        UpdateConnectionMotion(busy: true, animateStatus: false);
        optionsButton.Visibility = connect.Visibility = Visibility.Collapsed;
        var buttons = (Panel)connect.Parent;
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
        if (relay is not null && network != NetworkMode.Tcp) network = NetworkMode.Auto;

        var target = new ConnectionTarget(device.Endpoint?.Address ?? device.Relay!.DeviceId,
            device.Endpoint?.Port ?? 48200, false,
            device.VerifiedHostFingerprint ?? PasswordLoginSettings.ReadServerPin(device.TrustKey) ?? "",
            credential.Password, RequestedFeatures(), _preferences.FullScreen, Network: network, FullControl: true,
            UserName: credential.UserName, Relay: relay, RgbLossless: _preferences.RgbLossless, H264444: _preferences.H264444,
            AdditionalDirectEndpoints: directEndpoints, DeviceProfileId: device.Id, PathPreference: device.PathPreference,
            AddressPreference: device.AddressPreference, RequiredDirectEndpoint: device.RequiredDirectEndpoint, DirectoryAliases: aliases,
            Hevc444: _preferences.Hevc444, HybridTextRefinement: _preferences.HybridTextRefinement, ChromaBackend: _preferences.ChromaBackend);

        Show();
        await RunConnection(target);
        if (CurrentPhase == ConnectionPhase.Failed)
        {
            tryAgain.Visibility = change.Visibility = Visibility.Visible;
            LocalizedText.Bind<Button>(cancelConnection, "Content", "Devices.Close");
        }
    }

    private void ApplyManagedBackdrop(ImageSource? previewThumbnail)
    {
        managedBackdropImage.Source = previewThumbnail;
        if (previewThumbnail is not null)
        {
            managedBackdropLayer.Visibility = Visibility.Visible;
            managedHeroCard.SetResourceReference(Border.BackgroundProperty, "CardSurface");
            managedHeroCard.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
            managedHeroCard.BorderThickness = new Thickness(1);
            managedHeroCard.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 22,
                ShadowDepth = 4,
                Direction = 270,
                Color = Colors.Black,
                Opacity = 0.16
            };
        }
        else
        {
            managedBackdropLayer.Visibility = Visibility.Collapsed;
            managedHeroCard.Background = Brushes.Transparent;
            managedHeroCard.BorderBrush = null;
            managedHeroCard.BorderThickness = new Thickness(0);
            managedHeroCard.Effect = null;
        }
    }
}
