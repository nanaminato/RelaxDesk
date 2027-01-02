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
    private readonly ComboBox _servers = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _origin = new() { PlaceholderText = "https://relay.example.org" };
    private readonly TextBox _name = new() { MaxLength = 96 };
    private readonly CheckBox _proxy = new() { Content = D("UseSystemProxy"), IsChecked = true };
    private readonly TextBox _device = new() { MaxLength = 9 };
    private readonly TextBox _invite = new() { PasswordChar = '●', MaxLength = 32 };
    private readonly CheckBox _customAdmin = new() { Content = D("CustomAdmin") };
    private readonly TextBox _admin = new() { PlaceholderText = D("AdminOrigin"), IsVisible = false };
    private readonly SelectableTextBlock _fingerprint = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _reactivate;
    private readonly TextBlock _access = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SelectableTextBlock _identity = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _form = new() { Spacing = 10 };
    private readonly StackPanel _add = new() { Spacing = 10 };
    private readonly StackPanel _details = new() { Spacing = 10 };
    private readonly StackPanel _activation = new() { Spacing = 8, IsVisible = false };
    private readonly StackPanel _search = new() { Spacing = 8 };
    private readonly CheckBox _newProxy = new() { Content = D("UseSystemProxy"), IsChecked = true };
    private DeviceDirectorySettings? _draft;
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
        _library = library;
        _confirm = confirm;
        _lookup = lookup;
        _draft = draft?.Directory;
        Title = D(lookup ? "ViewerEntry" : "ServerManagerTitle");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 560;
        Height = 680;
        MinWidth = 430;
        MinHeight = 370;
        var heading = new TextBlock { Text = Title, FontWeight = FontWeight.SemiBold, FontSize = 22, Margin = new(0, 0, 0, 16) };
        var close = new Button { Content = Strings.Get("Common.Cancel"), HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        var footer = new StackPanel { Spacing = 8, Margin = new(0, 10, 0, 0), Children = { _status, close } };
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel { Margin = new(24, 18), Children =
            { heading, footer, new ScrollViewer { Content = _form } } };
        var add = new Button { Content = D("AddServer") };
        add.Click += (_, _) => ShowAdd(true);
        var back = new Button { Content = D("BackToServers") };
        back.Click += (_, _) => ShowAdd(false);
        var header = new StackPanel { Spacing = 8, Children = { Caption("SavedServers"), _servers, add } };
        _form.Children.Add(header);
        _form.Children.Add(_add);
        _form.Children.Add(_details);
        _add.Children.Add(back);
        _add.Children.Add(Caption("Origin"));
        _add.Children.Add(_origin);
        _add.Children.Add(new TextBlock { Text = D("AutoId"), TextWrapping = TextWrapping.Wrap });
        _add.Children.Add(_newProxy);
        _add.Children.Add(ActionButton("AddServerAction", Discover));
        _details.Children.Add(_identity);
        _details.Children.Add(_access);
        _details.Children.Add(ActionButton("RefreshAccess", RefreshAccess));
        _details.Children.Add(_reactivate = ActionButton("Reactivate", async token =>
        {
            await RefreshAccess(token);
            if (_reactivate?.IsVisible == true) _status.Text = D("AlreadyActive");
        }));
        _activation.Children.Add(Caption("Invite"));
        _activation.Children.Add(_invite);
        _activation.Children.Add(ActionButton("Activate", ActivateViewer));
        _details.Children.Add(_activation);
        _customAdmin.IsCheckedChanged += (_, _) => _admin.IsVisible = _customAdmin.IsChecked == true;
        var management = new StackPanel { Spacing = 8, Children =
        {
            _customAdmin, _admin,
            new WrapPanel { Children = { ActionButton("AdminOpen", OpenAdmin), ActionButton("AdminApprove", Approve) } }
        }};
        _details.Children.Add(new Expander { Header = D("AdminTitle"), Content = management,
            HorizontalAlignment = HorizontalAlignment.Stretch });
        _details.Children.Add(_fingerprint);
        _search.Children.Add(Caption("DeviceId"));
        _search.Children.Add(_device);
        _search.Children.Add(ActionButton("Lookup", Lookup));
        _details.Children.Add(_search);
        var settings = new StackPanel { Spacing = 8, Children =
        {
            Caption("DisplayName"), _name, _proxy,
            new WrapPanel { Children = { ActionButton("Save", Save), ActionButton("RemoveServer", Remove) } }
        }};
        _details.Children.Add(new Expander { Header = D("Title"), HorizontalAlignment = HorizontalAlignment.Stretch,
            IsExpanded = !lookup, Content = settings });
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

    private static TextBlock Caption(string key) => new() { Text = D(key), FontWeight = FontWeight.SemiBold };

    private Button ActionButton(string key, Func<CancellationToken, Task> action)
    {
        var button = new Button { Content = D(key), Margin = new(0, 0, 8, 0) };
        if (key is "Lookup" or "AddServerAction" or "Activate") button.Classes.Add("accent");
        button.Click += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            _form.IsEnabled = false;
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
                else _form.IsEnabled = true;
            }
        };
        return button;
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
        _adding = adding;
        _form.Children[0].IsVisible = !adding;
        _add.IsVisible = adding;
        _details.IsVisible = !adding && Selected is not null;
        _status.Text = !adding && Selected is null ? D("NoServers") : "";
        _invite.Text = "";
    }

    private void SelectServer()
    {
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

    private async Task Lookup(CancellationToken token)
    {
        if (Selected is not { } server) return;
        string id = _device.Text?.Trim() ?? "";
        if (!DeviceDirectoryProtocol.IsDeviceId(id)) { _status.Text = D("InvalidId"); return; }
        _status.Text = D("Searching");
        using var client = Client(server);
        var result = await client.Lookup(id, token);
        token.ThrowIfCancellationRequested();
        if (result is null) { _status.Text = D("NotOnline"); return; }
        if (!await _confirm(D("Lookup"), $"{D("LookupFound")}\n{result.DeviceId}\n{result.HostFingerprint}",
            D("UseDevice"), this, token)) { _status.Text = ""; return; }
        token.ThrowIfCancellationRequested();
        Close(new DeviceRelayTarget(server, result.DeviceId, result.HostFingerprint));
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
