using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Presentation;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class RelayEditor : Window
{
    private readonly DesktopLibrary _library;
    internal Action<DeviceDirectorySettings, ViewerAccessState?>? AccessObserved { get; init; }
    private Func<DeviceDirectorySettings, ECDsa> OpenKey { get; init; } = WindowsDeviceKey.OpenDesktopViewer;
    private readonly Func<string, string, string, Window, CancellationToken, Task<bool>> _confirm;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DeviceDirectorySettings? _draft;
    private DeviceRelayTarget? _resolved;
    private DeviceDirectorySettings[] _saved = [];
    private DeviceDirectorySettings[] _choices = [];
    private bool _busy;
    private bool _reloading;
    private CancellationTokenSource? _accessQuery;
    internal Func<Window, Task>? ManageServers { get; init; }
    internal Dictionary<(Uri, Guid), (ViewerAccessState State, DateTimeOffset At)> Confirmed { get; init; } = [];
    internal Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState>>? QueryAccess { get; init; }
    private readonly bool _lookup;
    private static string D(string key) => Strings.Get("Directory." + key);
    private DeviceDirectorySettings? Selected => (uint)_servers.SelectedIndex < (uint)_choices.Length
        ? _choices[_servers.SelectedIndex] : null;

    internal RelayEditor(DesktopLibrary library, bool lookup, DeviceRelayTarget? draft,
        Func<string, string, string, Window, CancellationToken, Task<bool>> confirm)
    {
        InitializeComponent();
        _library = library;
        _confirm = confirm;
        _lookup = lookup;
        _draft = draft?.Directory;
        Title = D(lookup ? "Title" : "ServerManagerTitle");
        ConfigureLayout(library.ReadAppearance());
        _closeButton.Content = Strings.Get(lookup ? "Common.Cancel" : "Common.Close");
        _closeButton.Click += (_, _) => Close();
        _useDevice.IsVisible = _footerSave.IsVisible = lookup;
        _useDevice.Content = D("UseDevice");
        _useDevice.Click += (_, _) => UseDevice();
        _device.TextChanging += (_, _) => ResetLookup();
        _pickerProxy.IsCheckedChanged += (_, _) =>
        {
            ResetLookup();
            if (!_reloading && IsVisible && _lookup) _ = RefreshAccess(_lifetime.Token);
        };
        ResetLookup();
        _saveButton.IsVisible = !lookup;
        WireAction(_footerSave, "Save", SavePicker);
        _savedServersLabel.Text = D("SavedServers");
        _manageButton.Content = D("ManageServers");
        _manageButton.Click += async (_, _) =>
        {
            if (ManageServers is null || _busy) return;
            var selected = Selected;
            var device = _device.Text;
            _accessQuery?.Cancel();
            await ManageServers(this);
            if (!IsVisible) return;
            try
            {
                Reload(selected);
                if (Selected is { } current && selected is not null && DeviceDirectoryCatalog.Same(current, selected))
                    _device.Text = device;
                await RefreshAccess(_lifetime.Token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                JsonException or NotSupportedException or System.Security.SecurityException)
            {
                _status.Text = Strings.Get("Devices.StorageError");
            }
        };
        _noServers.Text = D("NoServers");
        _originLabel.Text = D("Origin");
        _autoIdText.Text = D("AutoId");
        _newProxy.Content = D("UseSystemProxy");
        WireAction(_addAction, "AddServerAction", Discover);
        WireAction(_refreshAccessButton, "RefreshAccess", RefreshAccess);
        WireAction(_reactivate, "Reactivate", async token =>
        {
            await RefreshAccess(token);
            if (_reactivate.IsVisible) _status.Text = D("AlreadyActive");
        });
        _inviteLabel.Text = D("Invite");
        WireAction(_activateButton, "Activate", ActivateViewer);
        _customAdmin.Content = D("CustomAdmin");
        _adminLabel.Text = D("AdminOrigin");
        _customAdmin.IsCheckedChanged += (_, _) => _adminAddress.IsVisible = _customAdmin.IsChecked == true;
        _adminTitle.Text = D("AdminTitle");
        _adminChevron.Text = "\uE70D";
        _adminToggle.Click += (_, _) =>
        {
            _adminPanel.IsVisible = !_adminPanel.IsVisible;
            _adminChevron.Text = _adminPanel.IsVisible ? "\uE70D" : "\uE76C";
        };
        _invite.TextChanging += (_, _) => _activateButton.IsEnabled = !string.IsNullOrWhiteSpace(_invite.Text);
        _activateButton.IsEnabled = false;
        WireAction(_adminOpenButton, "AdminOpen", OpenAdmin);
        WireAction(_adminApproveButton, "AdminApprove", Approve);
        _deviceIdLabel.Text = D("DeviceId");
        WireAction(_lookupButton, "Lookup", Lookup);
        _settingsTitle.Text = D("Title");
        _serverIdLabel.Text = D("ServerId");
        _pickerProxy.Content = D("UseSystemProxy");
        _displayNameLabel.Text = D("DisplayName");
        _proxy.Content = D("UseSystemProxy");
        WireAction(_saveButton, "Save", Save);
        WireAction(_removeButton, "RemoveServer", Remove);
        _servers.SelectionChanged += (_, _) =>
        {
            if (_reloading) return;
            _reloading = true;
            SelectServer();
            _reloading = false;
            if (IsVisible) _ = RefreshAccess(_lifetime.Token);
        };
        Reload(_draft);
        if (_draft is not null && _saved.Any(item => DeviceDirectoryCatalog.Same(item, _draft))) _draft = null;
        if (draft is not null) _device.Text = draft.DeviceId;
        Opened += (_, _) =>
        {
            if (Screens.ScreenFromWindow(this) is { } screen)
                MaxHeight = screen.WorkingArea.Height / screen.Scaling * (lookup ? .90 : .95) - 32;
            if (_add.IsVisible) _origin.Focus();
            else if (lookup) _device.Focus();
            _ = RefreshAccess(_lifetime.Token);
        };
        Activated += (_, _) =>
        {
            if (IsLoaded && !_busy && !_lookup && _accessQuery is null && _details.IsVisible)
                _ = RefreshAccess(_lifetime.Token);
        };
        Closed += (_, _) =>
        {
            _accessQuery?.Cancel();
            _lifetime.Cancel();
            _invite.Text = "";
            if (!_busy) _lifetime.Dispose();
        };
    }

    internal void Manage(DeviceDirectorySettings? selected)
    {
        if (selected is null)
        {
            _details.IsVisible = false;
            _add.IsVisible = true;
            return;
        }
        Reload(selected);
        if (Selected is not { } current || !DeviceDirectoryCatalog.Same(current, selected))
            throw new IOException("Server was removed");
    }

    private void WireAction(Button button, string key, Func<CancellationToken, Task> action)
    {
        button.Content = D(key);
        button.Click += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            _form.IsEnabled = false;
            _footerSave.IsEnabled = _useDevice.IsEnabled = false;
            _status.Text = "";
            try { await action(_lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (System.ComponentModel.Win32Exception) when (key is "AdminOpen" or "AdminApprove") { _status.Text = D("Unavailable"); }
            catch (AuthenticationException) when (key == "Activate") { _status.Text = D("InviteRejected"); }
            catch (ServerIdentityChangedException) { _status.Text = D("ServerChanged"); }
            catch (HttpRequestException error) when (DeviceDirectoryClient.IsAuthenticationFailure(error))
            { _status.Text = D(key == "Activate" ? "InviteRejected" : "NotActivated"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
                HttpRequestException or OperationCanceledException or AuthenticationException or CryptographicException or
                JsonException or FormatException or ArgumentException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
            { _status.Text = D(key is "Save" or "RemoveServer" ? "SaveFailed" : "EndpointFailed"); }
            finally
            {
                _busy = false;
                if (_lifetime.IsCancellationRequested) _lifetime.Dispose();
                else
                {
                    _form.IsEnabled = true;
                    _footerSave.IsEnabled = Selected is not null;
                    _useDevice.IsEnabled = _resolved is not null;
                }
            }
        };
    }

    internal static void ApplyAccent(Control scope, AppearancePalette palette)
    {
        var accent = Brush.Parse(palette.Accent);
        foreach (string resource in new[] { "AccentButtonBackground", "AccentButtonBorderBrush",
            "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked", "AccentFillColorDefaultBrush" })
            scope.Resources[resource] = accent;
    }

    private void ConfigureLayout(AppearanceTheme theme)
    {
        var palette = AppearancePalette.For(theme);
        Width = _lookup ? 494 : 544;
        Background = Brush.Parse(palette.Background);
        Foreground = Brush.Parse(palette.Text);
        Resources["RelayBorder"] = Brush.Parse(palette.Border);
        Resources["RelaySurface"] = Brush.Parse(palette.Surface);
        Resources["RelaySecondary"] = Brush.Parse(palette.Secondary);
        ((DockPanel)Content!).Background = Background;
        ApplyAccent(this, palette);
        _adminToggle.Background = Brush.Parse(palette.Background);
        _addAction.Background = _useDevice.Background = Brush.Parse(palette.Accent);
        _removeButton.Background = Brush.Parse(theme == AppearanceTheme.Dark ? "#442726" : "#FDE7E9");
        _removeButton.Foreground = Brush.Parse(theme == AppearanceTheme.Dark ? "#FF99A4" : "#C42B1C");
        _removeButton.BorderBrush = Brush.Parse(theme == AppearanceTheme.Dark ? "#894049" : "#FFC1C6");
        _headerPanel.IsVisible = _search.IsVisible = _lookup;
        _identity.IsVisible = _settingsCard.IsVisible = _adminCard.IsVisible = _removeButton.IsVisible = !_lookup;
        if (!_lookup) return;
        _scroll.Background = Brush.Parse(palette.Surface);
        _footer.Background = Brush.Parse(palette.Layer);
        _footer.BorderBrush = Brush.Parse(palette.Border);
        _footer.BorderThickness = new(0, 1, 0, 0);
        _footer.Padding = new(24, 14);
        _form.Margin = new(24, 20, 24, 18);
        _authorizationCard.Classes.Remove("section");
        _authorizationCard.Margin = new(0, 8, 0, 0);
        _access.FontSize = 13;
        _access.FontWeight = FontWeight.Normal;
    }

    private void Reload(DeviceDirectorySettings? selected)
    {
        _reloading = true;
        _saved = _library.Directories();
        _choices = DeviceDirectoryCatalog.Merge(_saved.Cast<DeviceDirectorySettings?>().Append(_draft));
        _servers.ItemsSource = _choices.Select(server => string.IsNullOrWhiteSpace(server.DisplayName)
            ? server.Origin.AbsoluteUri : $"{server.DisplayName}\n{server.Origin.AbsoluteUri}").ToArray();
        int index = selected is null ? -1 : Array.FindIndex(_choices, item => DeviceDirectoryCatalog.Same(item, selected));
        _servers.SelectedIndex = _choices.Length == 0 ? -1 : Math.Max(0, index);
        _noServers.IsVisible = _choices.Length == 0;
        _add.IsVisible = !_lookup && Selected is null;
        SelectServer();
        _reloading = false;
        _scroll.ScrollToHome();
    }

    private void SelectServer()
    {
        _accessQuery?.Cancel();
        ResetLookup();
        _customAdmin.IsChecked = false;
        _admin.Text = "";
        _device.Text = _invite.Text = _status.Text = "";
        _details.IsVisible = _footerSave.IsEnabled = Selected is not null;
        _activation.IsVisible = _reactivate.IsVisible = _lastConfirmed.IsVisible = false;
        if (Selected is not { } server) return;
        _identity.Text = server.Origin.AbsoluteUri;
        _serverId.Text = server.ServerId.ToString("D");
        _access.Text = D("AccessUnchecked");
        _name.Text = server.DisplayName ?? "";
        _proxy.IsChecked = _pickerProxy.IsChecked = server.UseSystemProxy;
        if (!_lookup)
        {
            _admin.Text = DirectoryPreferences.ReadAdmin(server);
            _customAdmin.IsChecked = !string.IsNullOrEmpty(_admin.Text) &&
                ViewerAccess.AdminPage(_admin.Text) != ViewerAccess.AdminPage(server.Origin.AbsoluteUri);
            ShowLastConfirmed(server);
        }
    }

    private Task<bool> ConfirmCertificate(Uri origin, DirectoryCertificate certificate, CancellationToken token) =>
        _confirm(D("CertificateTitle"), Strings.Format("Directory.CertificatePrompt", origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")), D("Save"), this, token);

    private async Task Discover(CancellationToken token)
    {
        _status.Text = D("CheckingEndpoint");
        if (DeviceDirectorySettings.ParseOrigin(_origin.Text ?? "") is not { } origin)
        { _status.Text = D("InvalidSettings"); return; }
        var found = await DeviceDirectoryClient.Discover(origin, _newProxy.IsChecked == true, ConfirmCertificate, token);
        token.ThrowIfCancellationRequested();
        if (found is null) { _status.Text = D("CertificateDeclined"); return; }
        if (_library.Directories().Any(item => DeviceDirectoryCatalog.Same(item, found))) { Reload(found); await RefreshAccess(token); return; }
        if (_choices.Any(item => item.Origin == found.Origin && item.ServerId != found.ServerId))
        { _status.Text = D("ServerChanged"); return; }
        if (!await _confirm(D("Title"), Strings.Format("Directory.ConfirmServer", found.Origin.AbsoluteUri,
            found.ServerId.ToString("D")), D("AddServer"), this, token)) { _status.Text = D("ServerDeclined"); return; }
        token.ThrowIfCancellationRequested();
        _library.RememberDirectory(found);
        Reload(found);
        await RefreshAccess(token);
    }

    private DeviceDirectoryClient Client(DeviceDirectorySettings server) =>
        new(server) { OpenViewerKey = () => OpenKey(server) };

    private DeviceDirectorySettings? Current => _lookup && Selected is { } selected
        ? selected with { UseSystemProxy = _pickerProxy.IsChecked == true } : Selected;

    private async Task RefreshAccess(CancellationToken token)
    {
        _accessQuery?.Cancel();
        if (!_details.IsVisible || Current is not { } server || token.IsCancellationRequested) return;
        using var query = CancellationTokenSource.CreateLinkedTokenSource(token);
        _accessQuery = query;
        _access.Text = D("AccessChecking");
        _activation.IsVisible = _reactivate.IsVisible = false;
        try
        {
            using var client = Client(server);
            var state = await (QueryAccess?.Invoke(server, query.Token) ?? client.Status(query.Token));
            if (!query.IsCancellationRequested && Current == server) ApplyAccess(state);
        }
        catch (Exception error)
        {
            if (query.IsCancellationRequested || Current != server) return;
            AccessObserved?.Invoke(server, null);
            _access.Text = D(error is ServerIdentityChangedException ? "ServerChanged" : "AccessUnknown");
        }
        finally
        {
            if (_accessQuery == query) _accessQuery = null;
        }
    }

    private void ShowLastConfirmed(DeviceDirectorySettings server)
    {
        if (_lookup || !Confirmed.TryGetValue((server.Origin, server.ServerId), out var last)) return;
        _lastConfirmed.Text = Strings.Format("Directory.LastConfirmed", D("AccessShort" + last.State), last.At.ToString("g"));
        _lastConfirmed.IsVisible = true;
    }

    private void ApplyAccess(ViewerAccessState state)
    {
        if (Selected is not { } selected) return;
        AccessObserved?.Invoke(selected, state);
        Confirmed[(selected.Origin, selected.ServerId)] = (state, DateTimeOffset.Now);
        ShowLastConfirmed(selected);
        _access.Text = D("Access" + state);
        _reactivate.IsVisible = !_lookup && state == ViewerAccessState.Active;
        _activation.IsVisible = !_lookup && state == ViewerAccessState.Inactive;
        if (!_activation.IsVisible) _invite.Text = "";
    }

    private Uri? AdminPage(bool approval) => Selected is { } server
        ? ViewerAccess.AdminPage(_customAdmin.IsChecked == true ? _admin.Text ?? "" : server.Origin.AbsoluteUri, approval)
        : null;

    private async Task OpenAdmin(CancellationToken token)
    {
        if (AdminPage(false) is not { } page) { _status.Text = D("InvalidSettings"); return; }
        token.ThrowIfCancellationRequested();
        DirectoryPreferences.RememberAdmin(Selected!, page);
        if (!await Launcher.LaunchUriAsync(page)) _status.Text = D("Unavailable");
    }

    private async Task Approve(CancellationToken token)
    {
        if (Selected is not { } server) return;
        if (AdminPage(true) is not { } page) { _status.Text = D("InvalidSettings"); return; }
        using var client = Client(server);
        _status.Text = D("CheckingEndpoint");
        try
        {
            bool approved = await client.RequestApproval(item =>
            {
                token.ThrowIfCancellationRequested();
                _fingerprint.Text = item.Code + Environment.NewLine + item.Fingerprint;
                _fingerprint.IsVisible = true;
                _fingerprint.BringIntoView();
                _status.Text = D("AdminWaiting");
                DirectoryPreferences.RememberAdmin(server, page);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page.AbsoluteUri)
                    { UseShellExecute = true })?.Dispose();
            }, token);
            token.ThrowIfCancellationRequested();
            _status.Text = D(approved ? "AdminDone" : "AdminDenied");
            await RefreshAccess(token);
        }
        finally
        {
            _fingerprint.Text = "";
            _fingerprint.IsVisible = false;
        }
    }

    private async Task ActivateViewer(CancellationToken token)
    {
        if (!_activation.IsVisible || Selected is not { } server) return;
        var code = _invite.Text;
        _invite.Text = "";
        if (string.IsNullOrWhiteSpace(code)) { _status.Text = D("InviteRejected"); return; }
        using var client = Client(server);
        await client.Redeem(code, token);
        token.ThrowIfCancellationRequested();
        _status.Text = D("Activated");
        await RefreshAccess(token);
    }

    private void ResetLookup()
    {
        _resolved = null;
        _status.Text = "";
        _lookupResult.Text = "";
        _lookupResult.IsVisible = _useDevice.IsEnabled = false;
    }

    private void UseDevice()
    {
        if (!_busy && _resolved is { } target && target.Directory == Current &&
            target.DeviceId == _device.Text?.Trim()) Close(target);
    }

    private async Task Lookup(CancellationToken token)
    {
        ResetLookup();
        if (Current is not { } server) return;
        string id = _device.Text?.Trim() ?? "";
        if (!DeviceDirectoryProtocol.IsDeviceId(id)) { _status.Text = D("InvalidId"); return; }
        if (!await PersistPickerProxy(server, token)) return;
        _status.Text = D("Searching");
        using var client = Client(server);
        var result = await client.Lookup(id, token);
        token.ThrowIfCancellationRequested();
        if (result is null) { _status.Text = D("NotOnline"); return; }
        if (server != Current || id != _device.Text?.Trim()) return;
        _status.Text = "";
        _resolved = new(server, result.DeviceId, result.HostFingerprint);
        _lookupResult.Text = $"{D("LookupFound")}\n{result.DeviceId}\n{result.HostFingerprint}";
        _lookupResult.IsVisible = true;
        _useDevice.IsEnabled = !_busy;
    }

    private async Task<bool> PersistPickerProxy(DeviceDirectorySettings server, CancellationToken token)
    {
        if (server == Selected) return true;
        _status.Text = D("CheckingEndpoint");
        if (await DeviceDirectoryClient.VerifyEndpoint(server, token) is not null)
        {
            _status.Text = D("CertificateNotTrusted");
            return false;
        }
        token.ThrowIfCancellationRequested();
        if (Current != server) return false;
        _library.RememberDirectory(server, _saved.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, server)));
        string? id = _device.Text;
        Reload(server);
        _device.Text = id;
        await RefreshAccess(token);
        token.ThrowIfCancellationRequested();
        return true;
    }

    private async Task SavePicker(CancellationToken token)
    {
        if (Current is not { } server) return;
        if (!string.IsNullOrWhiteSpace(_device.Text))
        {
            if (_resolved is null) await Lookup(token);
            if (_resolved is { } target && target.Directory == Current && target.DeviceId == _device.Text?.Trim())
                Close(target);
            return;
        }
        if (await PersistPickerProxy(server, token)) Close();
    }

    private async Task Save(CancellationToken token)
    {
        if (Selected is not { } server) return;
        string label = _name.Text?.Trim() ?? "";
        var updated = server with { DisplayName = label.Length == 0 ? null : label, UseSystemProxy = _proxy.IsChecked == true };
        if (updated.UseSystemProxy != server.UseSystemProxy)
        {
            if (await DeviceDirectoryClient.VerifyEndpoint(updated, token) is { } certificate)
            {
                if (server.CertificateSha256 is not null || !await ConfirmCertificate(server.Origin, certificate, token))
                { _status.Text = D("CertificateDeclined"); return; }
                updated = updated with { CertificateSha256 = certificate.Sha256 };
                if (await DeviceDirectoryClient.VerifyEndpoint(updated, token) is not null)
                { _status.Text = D("EndpointFailed"); return; }
            }
        }
        token.ThrowIfCancellationRequested();
        _library.RememberDirectory(updated, _saved.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, server)));
        Reload(updated);
        await RefreshAccess(token);
        if (!token.IsCancellationRequested) _status.Text = D("SettingsSaved");
    }

    private async Task Remove(CancellationToken token)
    {
        if (Selected is not { } server || !await _confirm(D("RemoveServer"), server.Origin.AbsoluteUri,
            D("RemoveServer"), this, token)) return;
        token.ThrowIfCancellationRequested();
        try { _library.ForgetDirectory(server); }
        catch (InvalidDataException) { _status.Text = D("ServerInUse"); return; }
        Confirmed.Remove((server.Origin, server.ServerId));
        AccessObserved?.Invoke(server, null);
        Close();
    }
}
