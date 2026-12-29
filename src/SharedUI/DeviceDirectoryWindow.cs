using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.SharedUI;

internal sealed partial class DeviceDirectoryWindow : Window
{
    private readonly CheckBox _enabled = new();
    private readonly TextBox _origin = new() { MaxLength = 256 };
    private readonly CheckBox _useSystemProxy = new() { Margin = new(0, 8, 0, 0), IsChecked = true };
    private readonly Func<Uri, bool, CancellationToken, Task<DeviceDirectorySettings?>> _discover;
    private readonly Func<DeviceDirectorySettings, bool> _confirmServer;
    private readonly TextBox _deviceId = new() { MaxLength = 9 };
    private readonly TextBox _fingerprint = new() { IsReadOnly = true, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly TextBlock _accessStatus = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _lookup, _save, _connect;
    private readonly Button? _manageServers;
    private readonly Button? _accessRefresh;
    private readonly ComboBox? _serverPicker;
    private readonly IReadOnlyList<DeviceDirectorySettings>? _knownServers;
    private readonly Func<DeviceDirectorySettings, Task>? _rememberServer;
    private readonly Action<DeviceDirectorySettings?> _writeSettings;
    private readonly Func<DeviceDirectorySettings, string, CancellationToken, Task<DeviceDirectoryEntry?>> _lookupDevice;
    private readonly Action<DeviceDirectorySettings?>? _saved;
    private readonly Action<DeviceRelayTarget>? _selected;
    private readonly Func<DeviceDirectorySettings, CancellationToken, Task<DirectoryCertificate?>> _verifyEndpoint;
    private readonly Func<Uri, DirectoryCertificate, bool> _confirmCertificate;
    private readonly Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>>? _accessState;
    private readonly bool _viewer;
    private DeviceDirectorySettings? _remembered;
    private DeviceRelayTarget? _relayTarget;
    private CancellationTokenSource? _query;
    private CancellationTokenSource? _accessQuery;
    internal bool ManageServersRequested { get; private set; }

    internal DeviceDirectoryWindow(Window owner, Action<DeviceDirectorySettings?> writeSettings, DeviceDirectorySettings? current,
        bool viewer, Action<DeviceDirectorySettings?>? saved = null,
        Func<DeviceDirectorySettings, string, CancellationToken, Task<DeviceDirectoryEntry?>>? lookupDevice = null,
        Action<DeviceRelayTarget>? selected = null,
        Func<DeviceDirectorySettings, CancellationToken, Task<DirectoryCertificate?>>? verifyEndpoint = null,
        Func<Uri, DirectoryCertificate, bool>? confirmCertificate = null,
        IReadOnlyList<DeviceDirectorySettings>? knownServers = null,
        Func<DeviceDirectorySettings, Task>? rememberServer = null, string? currentDeviceId = null,
        Func<Uri, bool, CancellationToken, Task<DeviceDirectorySettings?>>? discover = null,
        Func<DeviceDirectorySettings, bool>? confirmServer = null,
        Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>>? accessStatus = null,
        bool manageServers = false)
    {
        Owner = owner;
        _viewer = viewer;
        Icon = owner.Icon;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        System.Windows.Media.TextOptions.SetTextFormattingMode(this, System.Windows.Media.TextFormattingMode.Display);
        _writeSettings = writeSettings;
        _saved = saved;
        _selected = selected;
        _lookupDevice = lookupDevice ?? LookupOnServer;
        _verifyEndpoint = verifyEndpoint ?? DeviceDirectoryClient.VerifyEndpoint;
        _confirmCertificate = confirmCertificate ?? ConfirmCertificate;
        _discover = discover ?? ((origin, proxy, token) => DeviceDirectoryClient.Discover(origin, proxy,
            (address, certificate, _) => Task.FromResult(_confirmCertificate(address, certificate)), token));
        _confirmServer = confirmServer ?? (Func<DeviceDirectorySettings, bool>)(server => FluentDialog.Confirm(this,
            Strings.Format("Directory.ConfirmServer", server.Origin.AbsoluteUri, server.ServerId.ToString("D")),
            Strings.Get("Directory.Title"), tone: FluentDialogTone.Question));
        _knownServers = knownServers;
        _rememberServer = rememberServer;
        _remembered = current;
        _accessState = accessStatus;
        LocalizedText.Bind(this, nameof(Title), "Directory.Title");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "AppBackground");
        SetResourceReference(ForegroundProperty, "ControlText");
        DesktopAppearance.ApplyWindowChrome(this, roundCorners: true);
        FluentMotion.AttachDialogEntrance(this);
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var content = new StackPanel { Margin = new(24, 20, 24, 18) };
        MaxHeight = SystemParameters.WorkArea.Height * 0.9;
        var scroll = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var bodyHost = new Border { Child = scroll };
        bodyHost.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        Grid.SetRow(bodyHost, 0);
        root.Children.Add(bodyHost);

        var divider = new Border { Height = 1 };
        divider.SetResourceReference(Border.BackgroundProperty, "SubtleDivider");
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var footer = new Border { Padding = new Thickness(24, 14, 24, 14), Child = actions };
        footer.SetResourceReference(Border.BackgroundProperty, "LayerSurface");
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;
        _enabled.IsChecked = current is not null || rememberServer is not null;
        LocalizedText.Bind(_enabled, nameof(Content), "Directory.UseServer");
        if (viewer)
        {
            _enabled.IsChecked = true;
            var candidates = new List<DeviceDirectorySettings?>();
            if (knownServers is not null) candidates.AddRange(knownServers);
            candidates.Add(current);
            var servers = DeviceDirectoryCatalog.Merge(candidates);
            _serverPicker = new ComboBox { MinHeight = 32, HorizontalContentAlignment = HorizontalAlignment.Left };
            var serverLabel = LocalizedText.Bind(new Label
            {
                Target = _serverPicker, Margin = new(0, 5, 0, 0), VerticalAlignment = VerticalAlignment.Center
            }, nameof(Content), "Directory.SavedServers");
            if (manageServers)
            {
                var header = new DockPanel { Margin = new(0, 5, 0, 0) };
                _manageServers = CompactActionButton("Directory.ManageServers");
                _manageServers.Click += (_, _) =>
                {
                    ManageServersRequested = true;
                    Close();
                };
                DockPanel.SetDock(_manageServers, Dock.Right);
                header.Children.Add(_manageServers);
                serverLabel.Margin = new Thickness(0);
                header.Children.Add(serverLabel);
                content.Children.Add(header);
            }
            else content.Children.Add(serverLabel);
            foreach (var server in servers)
                _serverPicker.Items.Add(new ComboBoxItem
                {
                    Tag = server,
                    Content = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(server.DisplayName)
                            ? server.Origin.AbsoluteUri : $"{server.DisplayName}\n{server.Origin.AbsoluteUri}",
                        TextWrapping = TextWrapping.Wrap,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        TextAlignment = TextAlignment.Left
                    }
                });
            content.Children.Add(_serverPicker);
            if (servers.Length == 0)
                content.Children.Add(LocalizedText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) },
                    nameof(TextBlock.Text), "Directory.NoServers"));
            else
            {
                int index = current is null ? -1 : Array.FindIndex(servers, server => DeviceDirectoryCatalog.Same(server, current));
                _serverPicker.SelectedIndex = index >= 0 ? index : 0;
                ApplyServer((DeviceDirectorySettings)((ComboBoxItem)_serverPicker.SelectedItem).Tag);
            }
            _serverPicker.SelectionChanged += (_, _) =>
            {
                if (_serverPicker.SelectedItem is not ComboBoxItem { Tag: DeviceDirectorySettings server }) return;
                ApplyServer(server);
                ResetLookup();
                if (IsLoaded) RefreshAccessStatus();
            };
            if (_accessState is not null)
            {
                var row = new DockPanel { Margin = new(0, 8, 0, 0) };
                _accessRefresh = ActionButton("Directory.RefreshAccess");
                _accessRefresh.Margin = new(8, 0, 0, 0);
                DockPanel.SetDock(_accessRefresh, Dock.Right);
                _accessRefresh.Click += (_, _) => RefreshAccessStatus();
                row.Children.Add(_accessRefresh);
                row.Children.Add(_accessStatus);
                content.Children.Add(row);
            }
            if (rememberServer is not null)
            {
                LocalizedText.Bind(_useSystemProxy, nameof(Content), "Directory.UseSystemProxy");
                content.Children.Add(_useSystemProxy);
            }
        }
        else
        {
            _enabled.Margin = new Thickness(0, 0, 0, 8);
            content.Children.Add(_enabled);
            _origin.Text = current?.Origin.AbsoluteUri ?? "";
            Field(content, _origin, "Directory.Origin");
            content.Children.Add(LocalizedText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 2, 0, 6) },
                nameof(TextBlock.Text), "Directory.AutoId"));
            _useSystemProxy.IsChecked = current?.UseSystemProxy ?? true;
            LocalizedText.Bind(_useSystemProxy, nameof(Content), "Directory.UseSystemProxy");
            content.Children.Add(_useSystemProxy);
        }
        _lookup = CompactActionButton("Directory.Lookup");
        if (viewer)
        {
            _deviceId.Text = currentDeviceId ?? "";
            Field(content, _deviceId, "Directory.DeviceId");
            _lookup.Margin = new Thickness(0, 8, 0, 0);
            content.Children.Add(_lookup);
            content.Children.Add(_fingerprint);
        }
        content.Children.Add(_status);
        _save = ActionButton("Directory.Save", primary: selected is null);
        _connect = ActionButton(rememberServer is null ? "Directory.ConnectRelay" : "Directory.UseDevice", primary: selected is not null);
        if (selected is not null) actions.Children.Add(_connect);
        var cancel = ActionButton("Common.Cancel", last: true);
        cancel.IsCancel = true;
        actions.Children.Add(_save);
        actions.Children.Add(cancel);

        _enabled.Checked += (_, _) => UpdateControls();
        _enabled.Unchecked += (_, _) => { ResetLookup(); UpdateControls(); };
        _origin.TextChanged += (_, _) => ResetLookup();
        _deviceId.TextChanged += (_, _) => ResetLookup();
        _useSystemProxy.Checked += (_, _) => ResetLookup();
        _useSystemProxy.Unchecked += (_, _) => ResetLookup();
        _lookup.Click += async (_, _) => await Lookup();
        _save.Click += async (_, _) => await Save();
        _connect.Click += (_, _) =>
        {
            if (_relayTarget is not { } target) return;
            _selected?.Invoke(target);
            DialogResult = true;
        };
        Loaded += (_, _) =>
        {
            if (viewer && _accessState is not null) RefreshAccessStatus();
        };
        Activated += (_, _) =>
        {
            if (IsLoaded && viewer && _accessState is not null) RefreshAccessStatus();
        };
        Closed += (_, _) =>
        {
            _query?.Cancel();
            _accessQuery?.Cancel();
        };
        UpdateControls();
    }

    private void ApplyServer(DeviceDirectorySettings server)
    {
        _remembered = server;
        _origin.Text = server.Origin.AbsoluteUri;
        _useSystemProxy.IsChecked = server.UseSystemProxy;
    }

    private static void Field(Panel panel, TextBox input, string key)
    {
        var label = new Label { Target = input, Padding = new Thickness(0), Margin = new(0, 6, 0, 4) };
        LocalizedText.Bind(label, nameof(Content), key);
        input.Margin = new Thickness(0, 0, 0, 6);
        panel.Children.Add(label);
        panel.Children.Add(input);
    }

    private static Button ActionButton(string key, bool primary = false, bool last = false)
    {
        var button = LocalizedText.Bind(
            new Button
            {
                MinWidth = 96,
                Padding = new(14, 6, 14, 6),
                Margin = last ? new Thickness(0) : new Thickness(0, 0, 8, 0)
            }, nameof(Content), key);
        if (primary) button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        return button;
    }

    private static Button CompactActionButton(string key) => LocalizedText.Bind(
        new Button
        {
            MinWidth = 76, Padding = new(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        }, nameof(Content), key);

    private void UpdateControls()
    {
        bool idle = _query is null;
        bool hasServer = !_viewer || ReadSettings() is not null;
        _enabled.IsEnabled = idle;
        _save.IsEnabled = idle && hasServer;
        if (_serverPicker is not null) _serverPicker.IsEnabled = idle;
        if (_viewer)
        {
            _lookup.IsEnabled = _deviceId.IsEnabled = idle && hasServer;
            _origin.IsEnabled = false;
            _useSystemProxy.IsEnabled = _rememberServer is not null && idle && hasServer;
            if (_accessRefresh is not null) _accessRefresh.IsEnabled = idle && hasServer;
        }
        else
        {
            _origin.IsEnabled = _useSystemProxy.IsEnabled = idle && _enabled.IsChecked == true;
        }
        _connect.IsEnabled = idle && _relayTarget is not null;
    }

    private void SetStatus(string key) => LocalizedText.Bind(_status, nameof(TextBlock.Text), key);

    private void ResetLookup()
    {
        _status.Text = "";
        _relayTarget = null;
        _fingerprint.Text = "";
        _fingerprint.Visibility = Visibility.Collapsed;
        UpdateControls();
    }

    private void RefreshAccessStatus()
    {
        _accessQuery?.Cancel();
        _accessQuery = null;
        if (_accessState is null || ReadSettings() is not { } settings)
        {
            _accessStatus.Text = "";
            return;
        }
        var cancellation = new CancellationTokenSource();
        _accessQuery = cancellation;
        _accessStatus.Text = Strings.Get("Directory.AccessChecking");
        _ = ObserveAccessAsync(settings, cancellation);
    }

    private async Task ObserveAccessAsync(DeviceDirectorySettings settings, CancellationTokenSource cancellation)
    {
        try
        {
            var state = await _accessState!(settings, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _accessStatus.Text = Strings.Get(state switch
            {
                ViewerAccessState.Active => "Directory.AccessActive",
                ViewerAccessState.Inactive => "Directory.AccessInactive",
                ViewerAccessState.Revoked => "Directory.AccessRevoked",
                _ => "Directory.AccessUnknown"
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException)
        {
            if (!cancellation.IsCancellationRequested) _accessStatus.Text = Strings.Get("Directory.ServerChanged");
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested) _accessStatus.Text = Strings.Get("Directory.AccessUnknown");
        }
        finally
        {
            if (ReferenceEquals(_accessQuery, cancellation)) _accessQuery = null;
            cancellation.Dispose();
        }
    }

    private DeviceDirectorySettings? ReadSettings()
    {
        if (_viewer)
            return _serverPicker?.SelectedItem is ComboBoxItem { Tag: DeviceDirectorySettings selected }
                ? selected with { UseSystemProxy = _useSystemProxy.IsChecked == true } : null;
        var origin = DeviceDirectorySettings.ParseOrigin(_origin.Text);
        if (origin is null) return null;
        var match = _remembered?.Origin == origin ? _remembered :
            _knownServers?.FirstOrDefault(server => server.Origin == origin);
        return match is null ? null : match with { UseSystemProxy = _useSystemProxy.IsChecked == true };
    }

    private async Task<DeviceDirectorySettings?> Resolve(Uri origin, CancellationToken cancellation)
    {
        if (ReadSettings() is { } known) return await VerifySettings(known, cancellation);
        var found = await _discover(origin, _useSystemProxy.IsChecked == true, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (found is null)
        {
            SetStatus("Directory.CertificateDeclined");
            return null;
        }
        if (_confirmServer(found)) return found;
        SetStatus("Directory.ServerDeclined");
        return null;
    }

    private bool ConfirmCertificate(Uri origin, DirectoryCertificate certificate) =>
        FluentDialog.Confirm(this, Strings.Format("Directory.CertificatePrompt", origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            Strings.Get("Directory.CertificateTitle"), tone: FluentDialogTone.Security);

    private async Task<DeviceDirectorySettings?> VerifySettings(DeviceDirectorySettings settings, CancellationToken cancellation)
    {
        var certificate = await _verifyEndpoint(settings, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (certificate is null) return settings;
        if (!_confirmCertificate(settings.Origin, certificate))
        {
            SetStatus(_rememberServer is null ? "Directory.CertificateDeclined" : "Directory.CertificateNotTrusted");
            return null;
        }
        cancellation.ThrowIfCancellationRequested();
        var confirmed = settings with { CertificateSha256 = certificate.Sha256 };
        var replacement = await _verifyEndpoint(confirmed, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (replacement is null) return confirmed;
        SetStatus("Directory.EndpointFailed");
        return null;
    }

    private bool TrySaveSettings(DeviceDirectorySettings? settings)
    {
        try { _writeSettings(settings); }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
        {
            SetStatus("Directory.SaveFailed");
            return false;
        }
        _remembered = settings;
        return true;
    }

    private async Task Save()
    {
        if (_query is not null) return;
        if (_selected is not null && _relayTarget is null)
        {
            // Saving from a device-ID picker must keep the entered ID. Look it up first
            // when the user did not press Lookup explicitly; an invalid or offline ID
            // must not silently close with no route selected.
            string pendingId = _deviceId.Text.Trim();
            if (pendingId.Length > 0)
            {
                if (!DeviceDirectoryProtocol.IsDeviceId(pendingId)) { SetStatus("Directory.InvalidId"); return; }
                await Lookup();
                if (_relayTarget is null) return;
            }
        }
        DeviceDirectorySettings? settings = null;
        if (_enabled.IsChecked == true)
        {
            var origin = ReadSettings()?.Origin ?? DeviceDirectorySettings.ParseOrigin(_origin.Text);
            if (origin is null) { SetStatus("Directory.InvalidSettings"); return; }
            using var cancellation = new CancellationTokenSource();
            _query = cancellation;
            SetStatus("Directory.CheckingEndpoint");
            UpdateControls();
            try
            {
                settings = await Resolve(origin, cancellation.Token);
                if (settings is null || !await Remember(settings) || cancellation.IsCancellationRequested) return;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); return; }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
                AuthenticationException or CryptographicException or JsonException or OperationCanceledException)
            { SetStatus("Directory.EndpointFailed"); return; }
            finally
            {
                _query = null;
                if (!cancellation.IsCancellationRequested) UpdateControls();
            }
        }
        if ((settings is null || _rememberServer is null) && !TrySaveSettings(settings)) return;
        _saved?.Invoke(settings);
        if (_selected is not null && _relayTarget is { } target) _selected(target);
        DialogResult = true;
    }

    private async Task Lookup()
    {
        if (_query is not null) return;
        if (ReadSettings() is not { Origin: var origin })
        { SetStatus("Directory.InvalidSettings"); return; }
        string id = _deviceId.Text.Trim();
        if (!DeviceDirectoryProtocol.IsDeviceId(id)) { SetStatus("Directory.InvalidId"); return; }
        using var cancellation = new CancellationTokenSource();
        _query = cancellation;
        ResetLookup();
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            var verified = await Resolve(origin, cancellation.Token);
            if (verified is null || !await Remember(verified)) return;
            if (_rememberServer is null && verified != _remembered && !TrySaveSettings(verified)) return;
            cancellation.Token.ThrowIfCancellationRequested();
            SetStatus("Directory.Searching");
            var entry = await _lookupDevice(verified, id, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            SetStatus(entry is null ? "Directory.NotOnline" : "Directory.LookupFound");
            if (entry is not null)
            {
                _relayTarget = new(verified, entry.DeviceId, entry.HostFingerprint);
                _fingerprint.Text = entry.HostFingerprint;
                _fingerprint.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or AuthenticationException or
            CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            _query = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }

    private async Task<bool> Remember(DeviceDirectorySettings settings)
    {
        if (_rememberServer is null) return true;
        try
        {
            await _rememberServer(settings);
            _remembered = settings;
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or SecurityException or
            UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            SetStatus("Directory.SaveFailed");
            return false;
        }
    }

    private static async Task<DeviceDirectoryEntry?> LookupOnServer(DeviceDirectorySettings settings, string id, CancellationToken cancellation)
    {
        using var client = new DeviceDirectoryClient(settings) { OpenViewerKey = () => WindowsDeviceKey.OpenViewer(settings) };
        return await client.Lookup(id, cancellation);
    }
}
