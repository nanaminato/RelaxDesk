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
    private readonly PasswordBox _invite = new() { MaxLength = 32, MinHeight = 28 };
    private readonly Button? _activate;
    private readonly TextBox _management = new() { MaxLength = 256 };
    private readonly Button? _approve, _manage;
    private readonly CheckBox _customAdmin = new() { Margin = new(0, 12, 0, 4) };
    private readonly CheckBox _useSystemProxy = new() { Margin = new(0, 8, 0, 0), IsChecked = true };
    private readonly TextBox _origin = new() { MaxLength = 256 };
    private readonly Func<Uri, bool, CancellationToken, Task<DeviceDirectorySettings?>> _discover;
    private readonly Func<DeviceDirectorySettings, bool> _confirmServer;
    private readonly TextBox _deviceId = new() { MaxLength = 9 };
    private readonly TextBox _fingerprint = new() { IsReadOnly = true, Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly Button _lookup, _save, _connect;
    private readonly ComboBox? _serverPicker;
    private readonly IReadOnlyList<DeviceDirectorySettings>? _knownServers;
    private readonly Func<DeviceDirectorySettings, Task>? _rememberServer;
    private readonly Action<DeviceDirectorySettings?> _writeSettings;
    private readonly Func<DeviceDirectorySettings, string, CancellationToken, Task<DeviceDirectoryEntry?>> _lookupDevice;
    private readonly Action<DeviceDirectorySettings?>? _saved;
    private readonly Action<DeviceRelayTarget>? _selected;
    private readonly Func<DeviceDirectorySettings, CancellationToken, Task<DirectoryCertificate?>> _verifyEndpoint;
    private readonly Func<Uri, DirectoryCertificate, bool> _confirmCertificate;
    private DeviceDirectorySettings? _remembered;
    private DeviceRelayTarget? _relayTarget;
    private CancellationTokenSource? _query;

    internal DeviceDirectoryWindow(Window owner, Action<DeviceDirectorySettings?> writeSettings, DeviceDirectorySettings? current,
        bool viewer, Action<DeviceDirectorySettings?>? saved = null,
        Func<DeviceDirectorySettings, string, CancellationToken, Task<DeviceDirectoryEntry?>>? lookupDevice = null,
        Action<DeviceRelayTarget>? selected = null,
        Func<DeviceDirectorySettings, CancellationToken, Task<DirectoryCertificate?>>? verifyEndpoint = null,
        Func<Uri, DirectoryCertificate, bool>? confirmCertificate = null,
        IReadOnlyList<DeviceDirectorySettings>? knownServers = null,
        Func<DeviceDirectorySettings, Task>? rememberServer = null, string? currentDeviceId = null,
        Func<Uri, bool, CancellationToken, Task<DeviceDirectorySettings?>>? discover = null,
        Func<DeviceDirectorySettings, bool>? confirmServer = null, bool administration = false)
    {
        Owner = owner;
        if (viewer)
        {
            // The directory uses the shared defaults instead of the Viewer's control overrides.
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/RelaxDesk.Viewer;component/Themes/ModernTheme.xaml", UriKind.Relative)
            });
        }
        UseLayoutRounding = true;
        _writeSettings = writeSettings;
        _saved = saved;
        _selected = selected;
        _lookupDevice = lookupDevice ?? LookupOnServer;
        _verifyEndpoint = verifyEndpoint ?? DeviceDirectoryClient.VerifyEndpoint;
        _confirmCertificate = confirmCertificate ?? ConfirmCertificate;
        _discover = discover ?? ((origin, proxy, token) => DeviceDirectoryClient.Discover(origin, proxy,
            (address, certificate, _) => Task.FromResult(_confirmCertificate(address, certificate)), token));
        _confirmServer = confirmServer ?? (server => MessageBox.Show(this,
            Strings.Format("Directory.ConfirmServer", server.Origin.AbsoluteUri, server.ServerId.ToString("D")),
            Strings.Get("Directory.Title"), MessageBoxButton.OKCancel, MessageBoxImage.Question,
            MessageBoxResult.Cancel) == MessageBoxResult.OK);
        _knownServers = knownServers;
        _rememberServer = rememberServer;
        _remembered = current;
        LocalizedText.Bind(this, nameof(Title), administration ? "Directory.AdminTitle" : "Directory.Title");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "AppBackground");
        SetResourceReference(ForegroundProperty, "ControlText");
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        var content = new StackPanel { Margin = new(20) };
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _enabled.IsChecked = current is not null || rememberServer is not null;
        LocalizedText.Bind(_enabled, nameof(Content), "Directory.UseServer");
        if (rememberServer is null) content.Children.Add(_enabled);
        if (knownServers is { Count: > 0 })
        {
            _serverPicker = new ComboBox { MinHeight = 32 };
            var label = LocalizedText.Bind(new Label { Target = _serverPicker }, nameof(Content), "Directory.SavedServers");
            content.Children.Add(label);
            content.Children.Add(_serverPicker);
            foreach (var server in knownServers)
                _serverPicker.Items.Add(new ComboBoxItem
                {
                    Tag = server,
                    Content = new TextBlock { Text = $"{server.Origin.AbsoluteUri}\n{server.ServerId:D}", TextWrapping = TextWrapping.Wrap }
                });
            _serverPicker.SelectedItem = _serverPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, current));
            _serverPicker.SelectionChanged += (_, _) =>
            {
                if (_serverPicker.SelectedItem is not ComboBoxItem { Tag: DeviceDirectorySettings selectedServer }) return;
                _remembered = selectedServer;
                _origin.Text = selectedServer.Origin.AbsoluteUri;
                if (administration) ResetAdmin();
                ResetLookup();
                _useSystemProxy.IsChecked = selectedServer.UseSystemProxy;
            };
        }
        _origin.Text = current?.Origin.AbsoluteUri ?? "";
        Field(content, _origin, "Directory.Origin");
        content.Children.Add(LocalizedText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0) },
            nameof(TextBlock.Text), "Directory.AutoId"));
        _useSystemProxy.IsChecked = current?.UseSystemProxy ?? true;
        LocalizedText.Bind(_useSystemProxy, nameof(Content), "Directory.UseSystemProxy");
        content.Children.Add(_useSystemProxy);
        _lookup = ActionButton("Directory.Lookup");
        if (viewer && !administration)
        {
            _deviceId.Text = currentDeviceId ?? "";
            Field(content, _deviceId, "Directory.DeviceId");
            content.Children.Add(_lookup);
            _activate = ActionButton("Directory.Activate");
            content.Children.Add(LocalizedText.Bind(new Label { Target = _invite }, nameof(Content), "Directory.Invite"));
            content.Children.Add(_invite);
            content.Children.Add(_activate);
            _activate.Click += async (_, _) => await Lookup(activate: true);
            _origin.TextChanged += (_, _) => _invite.Clear();
        }
        void ResetAdmin()
        {
            _management.Text = DirectoryPreferences.ReadAdmin(ReadSettings());
            _customAdmin.IsChecked = _management.Text.Length > 0 &&
                ViewerAccess.AdminPage(_management.Text) != ViewerAccess.AdminPage(_origin.Text);
        }
        if (administration)
        {
            content.Children.Add(LocalizedText.Bind(_customAdmin, nameof(Content), "Directory.CustomAdmin"));
            var custom = new StackPanel { Visibility = Visibility.Collapsed };
            Field(custom, _management, "Directory.AdminOrigin");
            content.Children.Add(custom);
            _customAdmin.Checked += (_, _) => custom.Visibility = Visibility.Visible;
            _customAdmin.Unchecked += (_, _) => custom.Visibility = Visibility.Collapsed;
            _origin.TextChanged += (_, _) => ResetAdmin();
            ResetAdmin();
            _manage = ActionButton("Directory.AdminOpen");
            _approve = ActionButton("Directory.AdminApprove");
            _manage.Click += (_, _) => OpenAdmin();
            _approve.Click += async (_, _) => await Lookup(approve: true);
            _manage.Margin = new(0, 16, 0, 0);
            _approve.Margin = new(0, 12, 0, 0);
            content.Children.Add(_manage);
            content.Children.Add(_approve);
        }
        if (viewer) content.Children.Add(_fingerprint);
        content.Children.Add(_status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _save = ActionButton("Directory.Save");
        _connect = ActionButton(rememberServer is null ? "Directory.ConnectRelay" : "Directory.UseDevice");
        if (selected is not null) actions.Children.Add(_connect);
        var cancel = ActionButton("Common.Cancel");
        cancel.IsCancel = true;
        actions.Children.Add(_save);
        actions.Children.Add(cancel);
        content.Children.Add(actions);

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
        Closed += (_, _) => _query?.Cancel();
        UpdateControls();
    }

    private static void Field(Panel panel, TextBox input, string key)
    {
        var label = new Label { Target = input, Margin = new(0, 5, 0, 0) };
        LocalizedText.Bind(label, nameof(Content), key);
        panel.Children.Add(label);
        panel.Children.Add(input);
    }

    private static Button ActionButton(string key) => LocalizedText.Bind(
        new Button { MinWidth = 90, Padding = new(10, 4, 10, 4), Margin = new(0, 8, 6, 0) }, nameof(Content), key);

    private void UpdateControls()
    {
        bool idle = _query is null;
        _enabled.IsEnabled = _save.IsEnabled = idle;
        if (_serverPicker is not null) _serverPicker.IsEnabled = idle;
        _origin.IsEnabled = _useSystemProxy.IsEnabled = _deviceId.IsEnabled = _lookup.IsEnabled = idle && _enabled.IsChecked == true;
        if (_activate is not null) _activate.IsEnabled = _invite.IsEnabled = _lookup.IsEnabled;
        if (_approve is not null && _manage is not null)
            _approve.IsEnabled = _manage.IsEnabled = _customAdmin.IsEnabled = _management.IsEnabled = idle;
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

    private DeviceDirectorySettings? ReadSettings()
    {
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
        MessageBox.Show(this, Strings.Format("Directory.CertificatePrompt", origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            Strings.Get("Directory.CertificateTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning,
            MessageBoxResult.Cancel) == MessageBoxResult.OK;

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
        if (_approve is not null && AdminPage() is null) { SetStatus("Directory.InvalidSettings"); return; }
        DeviceDirectorySettings? settings = null;
        if (_enabled.IsChecked == true)
        {
            if (DeviceDirectorySettings.ParseOrigin(_origin.Text) is not { } origin)
            { SetStatus("Directory.InvalidSettings"); return; }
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
        if (_approve is not null && settings is not null && AdminPage() is { } page)
        {
            try { DirectoryPreferences.RememberAdmin(settings, page); }
            catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
            { SetStatus("Directory.SaveFailed"); return; }
        }
        _saved?.Invoke(settings);
        DialogResult = true;
    }

    private Uri? AdminPage(bool approval = false) =>
        ViewerAccess.AdminPage(_customAdmin.IsChecked == true ? _management.Text : _origin.Text, approval);

    private void OpenAdmin(bool approval = false)
    {
        var page = AdminPage(approval);
        if (page is null) { SetStatus("Directory.InvalidSettings"); return; }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
            if (ReadSettings() is { } settings) DirectoryPreferences.RememberAdmin(settings, page);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or SecurityException or UnauthorizedAccessException)
        { SetStatus("Directory.Unavailable"); }
    }

    private async Task Lookup(bool activate = false, bool approve = false)
    {
        if (_query is not null) return;
        if (DeviceDirectorySettings.ParseOrigin(_origin.Text) is not { } origin)
        { SetStatus("Directory.InvalidSettings"); return; }
        if (approve && AdminPage() is null) { SetStatus("Directory.InvalidSettings"); return; }
        string id = _deviceId.Text.Trim();
        if (!activate && !approve && !DeviceDirectoryProtocol.IsDeviceId(id)) { SetStatus("Directory.InvalidId"); return; }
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
            if (activate || approve)
            {
                using var client = new DeviceDirectoryClient(verified) { OpenViewerKey = () => WindowsDeviceKey.OpenViewer(verified) };
                if (approve)
                {
                    bool ok = await client.RequestApproval(item =>
                    {
                        _fingerprint.Text = item.Code + Environment.NewLine + item.Fingerprint;
                        _fingerprint.TextWrapping = TextWrapping.Wrap;
                        _fingerprint.Visibility = Visibility.Visible;
                        _fingerprint.BringIntoView();
                        SetStatus("Directory.AdminWaiting");
                        OpenAdmin(approval: true);
                    }, cancellation.Token);
                    SetStatus(ok ? "Directory.AdminDone" : "Directory.AdminDenied");
                    return;
                }
                try
                {
                    await client.Redeem(_invite.Password, cancellation.Token);
                    _invite.Clear();
                    SetStatus("Directory.Activated");
                }
                catch (AuthenticationException) { SetStatus("Directory.InviteRejected"); }
                return;
            }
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
            if (approve) _fingerprint.Visibility = Visibility.Collapsed;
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
