using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using RelaxDesk.Core.Localization;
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
    private DeviceDirectorySettings? _draft;
    private DeviceRelayTarget? _resolved;
    private DeviceDirectorySettings[] _saved = [];
    private DeviceDirectorySettings[] _choices = [];
    private bool _busy;
    private bool _adding;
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
        Width = lookup ? 510 : 560;
        _closeButton.Content = Strings.Get("Common.Cancel");
        _closeButton.Click += (_, _) => Close();
        _useDevice.IsVisible = _footerSave.IsVisible = lookup;
        _useDevice.Content = D("UseDevice");
        _useDevice.Click += (_, _) => UseDevice();
        _device.TextChanging += (_, _) => ResetLookup();
        _proxy.IsCheckedChanged += (_, _) => ResetLookup();
        ResetLookup();
        _saveButton.IsVisible = !lookup;
        WireAction(_footerSave, "Save", Save);
        _savedServersLabel.Text = D("SavedServers");
        _addButton.Content = D("AddServer");
        _addButton.Click += (_, _) => ShowAdd(true);
        _backButton.Content = D("BackToServers");
        _backButton.Click += (_, _) => ShowAdd(false);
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
        _admin.PlaceholderText = D("AdminOrigin");
        _customAdmin.IsCheckedChanged += (_, _) => _admin.IsVisible = _customAdmin.IsChecked == true;
        _adminExpander.Header = D("AdminTitle");
        WireAction(_adminOpenButton, "AdminOpen", OpenAdmin);
        WireAction(_adminApproveButton, "AdminApprove", Approve);
        _deviceIdLabel.Text = D("DeviceId");
        WireAction(_lookupButton, "Lookup", Lookup);
        _settingsExpander.Header = D("Title");
        _settingsExpander.IsExpanded = !lookup;
        _displayNameLabel.Text = D("DisplayName");
        _proxy.Content = D("UseSystemProxy");
        WireAction(_saveButton, "Save", Save);
        WireAction(_removeButton, "RemoveServer", Remove);
        _servers.SelectionChanged += (_, _) => SelectServer();
        Reload(_draft);
        if (draft is not null) _device.Text = draft.DeviceId;
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _invite.Text = "";
            if (!_busy) _lifetime.Dispose();
        };
    }

    internal void Manage(DeviceDirectorySettings? selected)
    {
        if (selected is null)
        {
            ShowAdd(true);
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
                    _form.IsEnabled = _footerSave.IsEnabled = true;
                    _useDevice.IsEnabled = _resolved is not null;
                }
            }
        };
    }

    private void Reload(DeviceDirectorySettings? selected)
    {
        _saved = _library.Directories();
        _choices = DeviceDirectoryCatalog.Merge(_saved.Cast<DeviceDirectorySettings?>().Append(_draft));
        _servers.ItemsSource = _choices.Select(server => string.IsNullOrWhiteSpace(server.DisplayName)
            ? server.Origin.AbsoluteUri : $"{server.DisplayName} · {server.Origin.AbsoluteUri}").ToArray();
        int index = selected is null ? -1 : Array.FindIndex(_choices, item => DeviceDirectoryCatalog.Same(item, selected));
        _servers.SelectedIndex = _choices.Length == 0 ? -1 : Math.Max(0, index);
        SelectServer();
        ShowAdd(_choices.Length == 0);
    }

    private void ShowAdd(bool adding)
    {
        ResetLookup();
        _adding = adding;
        _form.Children[0].IsVisible = !adding;
        _add.IsVisible = adding;
        _details.IsVisible = !adding && Selected is not null;
        _status.Text = !adding && Selected is null ? D("NoServers") : "";
        _invite.Text = "";
    }

    private void SelectServer()
    {
        ResetLookup();
        _customAdmin.IsChecked = false;
        _admin.Text = "";
        _device.Text = _invite.Text = _status.Text = "";
        _details.IsVisible = !_adding && Selected is not null;
        _activation.IsVisible = _reactivate.IsVisible = false;
        if (Selected is not { } server) return;
        _identity.Text = $"{server.Origin.AbsoluteUri}\n{D("ServerId")}  {server.ServerId:D}";
        _access.Text = D("AccessUnchecked");
        _search.IsVisible = _lookup;
        _name.Text = server.DisplayName ?? "";
        _proxy.IsChecked = server.UseSystemProxy;
    }

    private Task<bool> ConfirmCertificate(Uri origin, DirectoryCertificate certificate, CancellationToken token) =>
        _confirm(D("CertificateTitle"), Strings.Format("Directory.CertificatePrompt", origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")), D("Save"), this, token);

    private async Task Discover(CancellationToken token)
    {
        if (DeviceDirectorySettings.ParseOrigin(_origin.Text ?? "") is not { } origin)
        { _status.Text = D("InvalidSettings"); return; }
        var found = await DeviceDirectoryClient.Discover(origin, _newProxy.IsChecked == true, ConfirmCertificate, token);
        token.ThrowIfCancellationRequested();
        if (found is null) { _status.Text = D("CertificateDeclined"); return; }
        if (_library.Directories().Any(item => DeviceDirectoryCatalog.Same(item, found))) { Reload(found); return; }
        if (_choices.Any(item => item.Origin == found.Origin && item.ServerId != found.ServerId))
        { _status.Text = D("ServerChanged"); return; }
        if (!await _confirm(D("Title"), Strings.Format("Directory.ConfirmServer", found.Origin.AbsoluteUri,
            found.ServerId.ToString("D")), D("AddServer"), this, token)) { _status.Text = D("ServerDeclined"); return; }
        token.ThrowIfCancellationRequested();
        _library.RememberDirectory(found);
        Reload(found);
    }

    private DeviceDirectoryClient Client(DeviceDirectorySettings server) =>
        new(server) { OpenViewerKey = () => OpenKey(server) };

    private async Task RefreshAccess(CancellationToken token)
    {
        if (Selected is not { } server) return;
        _access.Text = D("AccessChecking");
        AccessObserved?.Invoke(server, null);
        _activation.IsVisible = _reactivate.IsVisible = false;
        try
        {
            using var client = Client(server);
            var state = await client.Status(token);
            token.ThrowIfCancellationRequested();
            ApplyAccess(state);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        { _access.Text = D("AccessUnknown"); }
        catch { _access.Text = D("AccessUnknown"); throw; }
    }

    private void ApplyAccess(ViewerAccessState state)
    {
        if (Selected is { } selected) AccessObserved?.Invoke(selected, state);
        _access.Text = D("Access" + state);
        _reactivate.IsVisible = state == ViewerAccessState.Active;
        _activation.IsVisible = state == ViewerAccessState.Inactive;
        if (!_activation.IsVisible) _invite.Text = "";
    }

    private Uri? AdminPage(bool approval) => Selected is { } server
        ? ViewerAccess.AdminPage(_customAdmin.IsChecked == true ? _admin.Text ?? "" : server.Origin.AbsoluteUri, approval)
        : null;

    private async Task OpenAdmin(CancellationToken token)
    {
        if (AdminPage(false) is not { } page) { _status.Text = D("InvalidSettings"); return; }
        token.ThrowIfCancellationRequested();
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
        _lookupResult.Text = "";
        _lookupResult.IsVisible = _useDevice.IsEnabled = false;
    }

    private void UseDevice()
    {
        if (!_busy && _resolved is { } target && target.Directory == Selected &&
            target.DeviceId == _device.Text?.Trim()) Close(target);
    }

    private async Task Lookup(CancellationToken token)
    {
        ResetLookup();
        if (Selected is not { } server) return;
        string id = _device.Text?.Trim() ?? "";
        if (!DeviceDirectoryProtocol.IsDeviceId(id)) { _status.Text = D("InvalidId"); return; }
        _status.Text = D("Searching");
        using var client = Client(server);
        var result = await client.Lookup(id, token);
        token.ThrowIfCancellationRequested();
        if (result is null) { _status.Text = D("NotOnline"); return; }
        if (server != Selected || id != _device.Text?.Trim()) return;
        _status.Text = "";
        _resolved = new(server, result.DeviceId, result.HostFingerprint);
        _lookupResult.Text = $"{D("LookupFound")}\n{result.DeviceId}\n{result.HostFingerprint}";
        _lookupResult.IsVisible = true;
        _useDevice.IsEnabled = !_busy;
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
        _status.Text = D("SettingsSaved");
    }

    private async Task Remove(CancellationToken token)
    {
        if (Selected is not { } server || !await _confirm(D("RemoveServer"), server.Origin.AbsoluteUri,
            D("RemoveServer"), this, token)) return;
        token.ThrowIfCancellationRequested();
        try { _library.ForgetDirectory(server); }
        catch (InvalidDataException) { _status.Text = D("ServerInUse"); return; }
        if (_draft is not null && DeviceDirectoryCatalog.Same(server, _draft)) _draft = null;
        if (!_lookup) Close();
        else Reload(null);
    }
}
