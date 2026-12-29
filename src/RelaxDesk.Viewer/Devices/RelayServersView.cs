using System.ComponentModel;
using System.Diagnostics;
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
using RelaxDesk.SharedUI;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

/// <summary>The single place where the Viewer adds, removes and activates Relay servers.</summary>
internal sealed partial class RelayServersView : UserControl
{
    private readonly List<DeviceDirectorySettings> _servers;
    private readonly Func<DeviceDirectorySettings, Task> _rememberServer;
    private readonly Func<DeviceDirectorySettings, Task<bool>>? _forgetServer;
    private readonly Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>> _queryAccessStatus;
    private readonly Action? _closeAction;
    private readonly StackPanel _list = new(), _serverRows = new(), _detail = new(), _addPanel = new(), _invitation = new();
    private readonly Dictionary<(Uri Origin, Guid Id), (ViewerAccessState State, DateTimeOffset At)> _confirmed;
    private readonly Dictionary<(Uri Origin, Guid Id), ViewerAccessState?> _observed;
    private readonly ScrollViewer _scroll;
    private readonly TextBox _displayName = new() { MaxLength = 80 };
    private readonly TextBox _serverId = new() { IsReadOnly = true };
    private readonly CheckBox _detailProxy = new() { Margin = new(0, 8, 0, 0) };
    private readonly TextBlock _detailsOrigin = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _lastConfirmed = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _saveSettings, _checkAgain, _newServer, _back;
    private DeviceDirectorySettings? _selected;
    private Page _page;
    private enum Page { List, Details, Add }
    private readonly TextBox _origin = new() { MaxLength = 256 };
    private readonly CheckBox _useSystemProxy = new() { Margin = new(0, 8, 0, 0), IsChecked = true };
    private readonly PasswordBox _invite = new() { MaxLength = 32, MinHeight = 28 };
    private readonly CheckBox _customAdmin = new() { Margin = new(0, 12, 0, 4) };
    private readonly TextBox _management = new() { MaxLength = 256 };
    private readonly StackPanel _managementPanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox _fingerprint = new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        MaxHeight = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new(0, 8, 0, 0)
    };
    private readonly TextBlock _accessStatus = new()
    {
        TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 8, 0, 0)
    };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly Button _add, _refresh, _activate, _openAdmin, _approve;
    private readonly Button? _remove;
    private readonly bool _useEditorDialogs, _editorMode;
    private CancellationTokenSource? _operation, _accessQuery;
    private ViewerAccessState? _lastAccessState;
    private bool _accessChecking;

    internal RelayServersView(IEnumerable<DeviceDirectorySettings> servers,
        Func<DeviceDirectorySettings, Task> rememberServer,
        Func<DeviceDirectorySettings, Task<bool>>? forgetServer = null,
        Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>>? accessStatus = null,
        Action? closeAction = null,
        bool useEditorDialogs = false,
        bool editorMode = false,
        List<DeviceDirectorySettings>? sharedServers = null,
        Dictionary<(Uri Origin, Guid Id), ViewerAccessState?>? sharedObserved = null,
        Dictionary<(Uri Origin, Guid Id), (ViewerAccessState State, DateTimeOffset At)>? sharedConfirmed = null)
    {
        _rememberServer = rememberServer;
        _forgetServer = forgetServer;
        _queryAccessStatus = accessStatus ?? DirectoryAccess.StatusAsync;
        _closeAction = closeAction;
        _useEditorDialogs = useEditorDialogs;
        _editorMode = editorMode;
        _servers = sharedServers ?? [.. DeviceDirectoryCatalog.Merge(servers)];
        _observed = sharedObserved ?? [];
        _confirmed = sharedConfirmed ?? [];
        var content = new StackPanel { Margin = new(20) };
        Content = _scroll = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        content.Children.Add(_list);
        _list.Children.Add(LocalizedText.Bind(new TextBlock { FontWeight = FontWeights.SemiBold },
            nameof(TextBlock.Text), "Directory.SavedServers"));
        _list.Children.Add(_serverRows);
        _newServer = ActionButton("Directory.AddServer");
        _newServer.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        _newServer.HorizontalAlignment = HorizontalAlignment.Left;
        _list.Children.Add(_newServer);
        _newServer.Click += (_, _) =>
        {
            if (_useEditorDialogs)
            {
                OpenEditorDialog(null, add: true);
                return;
            }
            _origin.Clear();
            _useSystemProxy.IsChecked = true;
            ShowPage(Page.Add);
            _origin.Focus();
        };

        _back = ActionButton("Directory.BackToServers");
        _back.HorizontalAlignment = HorizontalAlignment.Left;
        _back.Click += (_, _) => { ShowPage(Page.List); FocusServerRow(); };
        content.Children.Add(_back);
        content.Children.Add(_addPanel);
        Field(_addPanel, _origin, "Directory.Origin");
        _addPanel.Children.Add(LocalizedText.Bind(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0)
        }, nameof(TextBlock.Text), "Directory.AutoId"));
        LocalizedText.Bind(_useSystemProxy, nameof(Content), "Directory.UseSystemProxy");
        _addPanel.Children.Add(_useSystemProxy);
        _add = ActionButton("Directory.AddServerAction");
        _add.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        _addPanel.Children.Add(_add);

        content.Children.Add(_detail);
        _detailsOrigin.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        _detailsOrigin.FontSize = 12.5;
        _detailsOrigin.Margin = new Thickness(0, 0, 0, 10);
        _detail.Children.Add(_detailsOrigin);

        var settingsBody = new StackPanel();
        settingsBody.Children.Add(SectionTitle("Directory.Title"));
        Field(settingsBody, _displayName, "Directory.DisplayName");
        Field(settingsBody, _serverId, "Directory.ServerId");
        _detailProxy.Margin = new Thickness(0, 0, 0, 6);
        LocalizedText.Bind(_detailProxy, nameof(Content), "Directory.UseSystemProxy");
        settingsBody.Children.Add(_detailProxy);
        _saveSettings = ActionButton("Directory.Save");
        _saveSettings.HorizontalAlignment = HorizontalAlignment.Right;
        _saveSettings.Margin = new Thickness(0, 2, 0, 0);
        settingsBody.Children.Add(_saveSettings);
        _saveSettings.Click += async (_, _) => await SaveSettingsAsync();
        _detail.Children.Add(SectionCard(settingsBody));

        var authorizationBody = new StackPanel();
        var accessRow = new DockPanel();
        _accessStatus.Margin = new Thickness(0);
        _accessStatus.FontWeight = FontWeights.SemiBold;
        _accessStatus.FontSize = 14;
        _refresh = ActionButton("Directory.RefreshAccess");
        _refresh.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(_refresh, Dock.Right);
        accessRow.Children.Add(_refresh);
        accessRow.Children.Add(_accessStatus);
        authorizationBody.Children.Add(accessRow);
        _lastConfirmed.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
        _lastConfirmed.FontSize = 12.5;
        _lastConfirmed.Margin = new Thickness(0, 4, 0, 0);
        authorizationBody.Children.Add(_lastConfirmed);

        Field(_invitation, _invite, "Directory.Invite");
        _activate = ActionButton("Directory.Activate");
        _activate.HorizontalAlignment = HorizontalAlignment.Right;
        _activate.Margin = new Thickness(0, 0, 0, 2);
        _invitation.Children.Add(_activate);
        authorizationBody.Children.Add(_invitation);
        authorizationBody.Children.Add(_fingerprint);
        _checkAgain = ActionButton("Directory.Reactivate");
        _checkAgain.HorizontalAlignment = HorizontalAlignment.Right;
        _checkAgain.Margin = new Thickness(0, 8, 0, 0);
        _checkAgain.Click += (_, _) => RefreshAccessStatus(reactivation: true);
        authorizationBody.Children.Add(_checkAgain);
        _detail.Children.Add(SectionCard(authorizationBody));

        var adminExpander = LocalizedText.Bind(new Expander(),
            "Header", "Directory.AdminTitle");
        var adminPanel = new StackPanel { Margin = new(0, 4, 0, 0) };
        _customAdmin.Margin = new Thickness(0, 0, 0, 4);
        LocalizedText.Bind(_customAdmin, nameof(Content), "Directory.CustomAdmin");
        adminPanel.Children.Add(_customAdmin);
        Field(_managementPanel, _management, "Directory.AdminOrigin");
        adminPanel.Children.Add(_managementPanel);
        _openAdmin = ActionButton("Directory.AdminOpen");
        _approve = ActionButton("Directory.AdminApprove");
        _openAdmin.Margin = new Thickness(0, 0, 6, 0);
        _approve.Margin = new Thickness(0, 0, 0, 0);
        var adminActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        adminActions.Children.Add(_openAdmin);
        adminActions.Children.Add(_approve);
        adminPanel.Children.Add(adminActions);
        adminExpander.Content = adminPanel;
        _detail.Children.Add(SectionCard(adminExpander));

        _remove = forgetServer is null ? null : ActionButton("Directory.RemoveServer");
        if (_remove is not null)
        {
            if (TryFindResource("DangerButton") is Style danger) _remove.Style = danger;
            _remove.HorizontalAlignment = HorizontalAlignment.Left;
            _remove.Margin = new Thickness(0, 10, 0, 0);
            _detail.Children.Add(_remove);
        }
        content.Children.Add(_status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (closeAction is not null)
        {
            var close = ActionButton("Common.Close");
            close.IsCancel = true;
            close.Click += (_, _) => closeAction();
            actions.Children.Add(close);
        }
        content.Children.Add(actions);

        _customAdmin.Checked += (_, _) => _managementPanel.Visibility = Visibility.Visible;
        _customAdmin.Unchecked += (_, _) => _managementPanel.Visibility = Visibility.Collapsed;
        _add.Click += async (_, _) => await AddServerAsync();
        _refresh.Click += (_, _) => RefreshAccessStatus();
        _activate.Click += async (_, _) => await ActivateAsync();
        _invite.PasswordChanged += (_, _) => UpdateControls();
        _openAdmin.Click += (_, _) => OpenAdmin();
        _approve.Click += async (_, _) => await ApproveAsync();
        if (_remove is not null) _remove.Click += async (_, _) => await RemoveAsync();
        IsVisibleChanged += (_, _) =>
        {
            RefreshAfterActivation();
        };

        ShowPage(Page.List);
    }

    internal void RefreshAfterActivation()
    {
        if (IsVisible && IsLoaded && _page == Page.Details && _operation is null) RefreshAccessStatus();
    }

    internal void CancelOperations()
    {
        _operation?.Cancel();
        _accessQuery?.Cancel();
    }

    private DeviceDirectorySettings? Selected => _page == Page.Details ? _selected : null;

    private static (Uri Origin, Guid Id) Key(DeviceDirectorySettings server) => (server.Origin, server.ServerId);

    private static string AccessKey(ViewerAccessState? state) => state switch
    {
        ViewerAccessState.Active => "Directory.AccessActive",
        ViewerAccessState.Inactive => "Directory.AccessInactive",
        ViewerAccessState.Revoked => "Directory.AccessRevoked",
        _ => "Directory.AccessUnknown"
    };

    private static string AccessShortKey(ViewerAccessState? state) => state switch
    {
        ViewerAccessState.Active => "Directory.AccessShortActive",
        ViewerAccessState.Inactive => "Directory.AccessShortInactive",
        ViewerAccessState.Revoked => "Directory.AccessShortRevoked",
        _ => "Directory.AccessShortUnknown"
    };

    private void RenderServers()
    {
        _serverRows.Children.Clear();
        if (_servers.Count == 0)
            _serverRows.Children.Add(LocalizedText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) },
                nameof(TextBlock.Text), "Directory.NoServers"));
        foreach (var server in _servers)
        {
            var label = new StackPanel();
            bool named = !string.IsNullOrWhiteSpace(server.DisplayName);
            label.Children.Add(new TextBlock
            {
                Text = named ? server.DisplayName : server.Origin.AbsoluteUri,
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold
            });
            if (named)
            {
                var originText = new TextBlock { Text = server.Origin.AbsoluteUri, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(0, 2, 0, 0) };
                originText.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
                label.Children.Add(originText);
            }
            var stateText = LocalizedText.Bind(new TextBlock { FontSize = 12, Margin = new(0, 2, 0, 0) }, nameof(TextBlock.Text),
                _observed.TryGetValue(Key(server), out var state) ? AccessKey(state) : "Directory.AccessUnchecked");
            stateText.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
            label.Children.Add(stateText);
            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(label, 0);
            var chevron = new TextBlock
            {
                Text = "\uE76C",
                FontFamily = Application.Current?.TryFindResource("FluentIconFont") as System.Windows.Media.FontFamily
                    ?? new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            chevron.SetResourceReference(TextBlock.ForegroundProperty, "ControlTextSecondary");
            Grid.SetColumn(chevron, 1);
            rowGrid.Children.Add(label);
            rowGrid.Children.Add(chevron);
            var row = new Button
            {
                Tag = server,
                Content = rowGrid,
                Margin = new(0, 6, 0, 0),
                Padding = new Thickness(12, 9, 12, 9),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            row.Click += (_, _) =>
            {
                if (_useEditorDialogs) OpenEditorDialog(server, add: false);
                else ShowDetails(server);
            };
            _serverRows.Children.Add(row);
        }
    }

    private void FocusServerRow(DeviceDirectorySettings? selected = null)
    {
        selected ??= _selected;
        var row = _serverRows.Children.OfType<Button>().FirstOrDefault(button =>
            selected is not null && button.Tag is DeviceDirectorySettings server && DeviceDirectoryCatalog.Same(server, selected));
        if (row is not null) { row.Focus(); row.BringIntoView(); }
        else _newServer.Focus();
    }

    private void ShowPage(Page page)
    {
        _page = page;
        _accessQuery?.Cancel();
        _accessQuery = null;
        _accessChecking = false;
        _invite.Clear();
        _list.Visibility = page == Page.List ? Visibility.Visible : Visibility.Collapsed;
        _detail.Visibility = page == Page.Details ? Visibility.Visible : Visibility.Collapsed;
        _addPanel.Visibility = page == Page.Add ? Visibility.Visible : Visibility.Collapsed;
        _back.Visibility = _editorMode || page == Page.List ? Visibility.Collapsed : Visibility.Visible;
        SetStatus("");
        if (page == Page.List) RenderServers();
        _scroll.ScrollToTop();
        UpdateControls();
    }

    private void ShowDetails(DeviceDirectorySettings server)
    {
        _selected = server;
        ShowPage(Page.Details);
        ApplyServer();
        if (!_editorMode) _back.Focus();
    }

    internal void BeginEditor(DeviceDirectorySettings? server, bool add)
    {
        if (!_editorMode) throw new InvalidOperationException("The Relay manager is not an editor dialog.");
        if (add)
        {
            _origin.Clear();
            _useSystemProxy.IsChecked = true;
            ShowPage(Page.Add);
            if (IsLoaded) _origin.Focus();
            else Loaded += (_, _) => _origin.Focus();
        }
        else if (server is not null)
        {
            ShowDetails(server);
        }
    }

    private void OpenEditorDialog(DeviceDirectorySettings? server, bool add)
    {
        if (Window.GetWindow(this) is not { } owner) return;
        var dialog = new RelayServerEditorWindow(owner, _servers, server, add,
            _rememberServer, _forgetServer, _queryAccessStatus, _observed, _confirmed);
        dialog.ShowDialog();
        RenderServers();
        FocusServerRow(server);
    }

    private void ApplyServer()
    {
        _accessQuery?.Cancel();
        _accessQuery = null;
        _accessChecking = false;
        _lastAccessState = null;
        _accessStatus.Text = "";
        _lastConfirmed.Text = "";
        _fingerprint.Text = "";
        _fingerprint.Visibility = Visibility.Collapsed;
        _status.Text = "";
        if (Selected is { } server)
        {
            _displayName.Text = server.DisplayName ?? "";
            _detailProxy.IsChecked = server.UseSystemProxy;
            _detailsOrigin.Text = server.Origin.AbsoluteUri;
            _serverId.Text = server.ServerId.ToString("D");
            try
            {
                _management.Text = DirectoryPreferences.ReadAdmin(server);
            }
            catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException)
            {
                _management.Text = "";
            }
            _customAdmin.IsChecked = _management.Text.Length > 0 &&
                ViewerAccess.AdminPage(_management.Text) != ViewerAccess.AdminPage(server.Origin.AbsoluteUri);
            _managementPanel.Visibility = _customAdmin.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            _management.Text = "";
            _customAdmin.IsChecked = false;
            _managementPanel.Visibility = Visibility.Collapsed;
        }
        if (Selected is { } current) ShowLastConfirmed(current);
        UpdateControls();
        if (IsLoaded) RefreshAccessStatus();
    }

    private static void Field(Panel panel, Control input, string key)
    {
        var label = new Label { Target = input, Margin = new(0, 5, 0, 0) };
        LocalizedText.Bind(label, nameof(Content), key);
        panel.Children.Add(label);
        panel.Children.Add(input);
    }

    private static TextBlock SectionTitle(string key) => LocalizedText.Bind(new TextBlock
    {
        FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8)
    }, nameof(TextBlock.Text), key);

    private static Border SectionCard(UIElement content)
    {
        var card = new Border
        {
            Child = content, Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10),
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        card.SetResourceReference(Border.BorderBrushProperty, "CardBorder");
        return card;
    }

    private static Button ActionButton(string key) => LocalizedText.Bind(
        new Button { MinWidth = 90, Padding = new(10, 4, 10, 4), Margin = new(0, 8, 6, 0) }, nameof(Content), key);

    private void SetStatus(string key) => LocalizedText.Bind(_status, nameof(TextBlock.Text), key);

    private void UpdateControls()
    {
        bool idle = _operation is null;
        var selected = Selected;
        bool activation = selected is not null && !_accessChecking &&
            _lastAccessState == ViewerAccessState.Inactive;
        _invitation.Visibility = activation ? Visibility.Visible : Visibility.Collapsed;
        _checkAgain.Visibility = _lastAccessState == ViewerAccessState.Active ? Visibility.Visible : Visibility.Collapsed;
        _checkAgain.IsEnabled = idle && !_accessChecking;
        _displayName.IsEnabled = _detailProxy.IsEnabled = _saveSettings.IsEnabled = idle && selected is not null;
        _back.IsEnabled = idle;
        _newServer.IsEnabled = idle;
        _origin.IsEnabled = _useSystemProxy.IsEnabled = _add.IsEnabled = idle;
        _invite.IsEnabled = idle && activation;
        _activate.IsEnabled = idle && activation && !string.IsNullOrWhiteSpace(_invite.Password);
        _customAdmin.IsEnabled = _management.IsEnabled = idle && selected is not null;
        _openAdmin.IsEnabled = _approve.IsEnabled = _refresh.IsEnabled = idle && selected is not null;
        if (_remove is not null) _remove.IsEnabled = idle && selected is not null;
    }

    private void RefreshAccessStatus(bool reactivation = false)
    {
        _accessQuery?.Cancel();
        _accessQuery = null;
        _accessChecking = false;
        if (Selected is not { } server)
        {
            _accessStatus.Text = "";
            _lastAccessState = null;
            UpdateControls();
            return;
        }
        var cancellation = new CancellationTokenSource();
        _accessQuery = cancellation;
        _accessChecking = true;
        _accessStatus.Text = Strings.Get("Directory.AccessChecking");
        UpdateControls();
        _ = QueryAccessAsync(server, cancellation, reactivation);
    }

    private async Task QueryAccessAsync(DeviceDirectorySettings server, CancellationTokenSource cancellation, bool reactivation)
    {
        try
        {
            var state = await _queryAccessStatus(server, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (Selected is not { } current || !DeviceDirectoryCatalog.Same(current, server)) return;
            _lastAccessState = state;
            _observed[Key(server)] = state;
            if (state is { } verified)
            {
                _confirmed[Key(server)] = (verified, DateTimeOffset.Now);
                if (verified != ViewerAccessState.Inactive) _invite.Clear();
            }
            ShowLastConfirmed(server);
            _accessStatus.Text = Strings.Get(AccessKey(state));
            if (reactivation && state == ViewerAccessState.Active) SetStatus("Directory.AlreadyActive");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                _lastAccessState = null;
                _observed[Key(server)] = null;
                _accessStatus.Text = Strings.Get("Directory.ServerChanged");
            }
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                _lastAccessState = null;
                _observed[Key(server)] = null;
                _accessStatus.Text = Strings.Get("Directory.AccessUnknown");
            }
        }
        finally
        {
            bool current = ReferenceEquals(_accessQuery, cancellation);
            if (current)
            {
                _accessQuery = null;
                _accessChecking = false;
            }
            cancellation.Dispose();
            if (current) UpdateControls();
        }
    }

    private void ShowLastConfirmed(DeviceDirectorySettings server)
    {
        if (_confirmed.TryGetValue(Key(server), out var evidence))
            LocalizedText.Bind(_lastConfirmed, nameof(TextBlock.Text), () => Strings.Format(
                "Directory.LastConfirmed", Strings.Get(AccessShortKey(evidence.State)), evidence.At.ToString("g")));
    }

    private async Task AddServerAsync()
    {
        if (_operation is not null) return;
        if (DeviceDirectorySettings.ParseOrigin(_origin.Text) is not { } origin)
        { SetStatus("Directory.InvalidSettings"); return; }
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            var found = await DeviceDirectoryClient.Discover(origin, _useSystemProxy.IsChecked == true,
                (address, certificate, _) => Task.FromResult(ConfirmCertificate(address, certificate)), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (found is null) { SetStatus("Directory.CertificateDeclined"); return; }
            var existing = _servers.FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, found));
            if (existing is not null) { ShowDetails(existing); return; }
            if (!ConfirmServer(found)) { SetStatus("Directory.ServerDeclined"); return; }
            try { await _rememberServer(found); }
            catch (Exception error) when (ComputerLibrary.StorageError(error))
            { SetStatus("Directory.SaveFailed"); return; }
            _servers.Insert(0, found);
            ShowDetails(found);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.EndpointFailed"); }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }

    private async Task SaveSettingsAsync()
    {
        if (_operation is not null || Selected is not { } server) return;
        string label = _displayName.Text.Trim();
        var updated = server with { DisplayName = label.Length == 0 ? null : label, UseSystemProxy = _detailProxy.IsChecked == true };
        if (updated == server) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        UpdateControls();
        try
        {
            if (updated.UseSystemProxy != server.UseSystemProxy)
            {
                SetStatus("Directory.CheckingEndpoint");
                var certificate = await DeviceDirectoryClient.VerifyEndpoint(updated, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (certificate is not null)
                {
                    if (!ConfirmCertificate(server.Origin, certificate))
                    { SetStatus("Directory.CertificateDeclined"); return; }
                    updated = updated with { CertificateSha256 = certificate.Sha256 };
                    // Confirm the server identity using the replacement certificate before saving anything.
                    if (await DeviceDirectoryClient.VerifyEndpoint(updated, cancellation.Token) is not null)
                    { SetStatus("Directory.EndpointFailed"); return; }
                }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            try { await _rememberServer(updated); }
            catch (Exception error) when (ComputerLibrary.StorageError(error))
            { SetStatus("Directory.SaveFailed"); return; }
            int index = _servers.FindIndex(item => DeviceDirectoryCatalog.Same(item, server));
            _servers[index] = updated;
            _selected = updated;
            SetStatus("Directory.SettingsSaved");
            if (updated.UseSystemProxy != server.UseSystemProxy) RefreshAccessStatus();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ServerIdentityChangedException) { SetStatus("Directory.ServerChanged"); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.EndpointFailed"); }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }

    private bool ConfirmCertificate(Uri origin, DirectoryCertificate certificate) =>
        FluentDialog.Confirm(Window.GetWindow(this), Strings.Format("Directory.CertificatePrompt", origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            Strings.Get("Directory.CertificateTitle"), tone: FluentDialogTone.Security);

    private bool ConfirmServer(DeviceDirectorySettings server) =>
        FluentDialog.Confirm(Window.GetWindow(this), Strings.Format("Directory.ConfirmServer", server.Origin.AbsoluteUri, server.ServerId.ToString("D")),
            Strings.Get("Directory.Title"), tone: FluentDialogTone.Question);

    private async Task ActivateAsync()
    {
        if (_operation is not null || _accessChecking || _lastAccessState != ViewerAccessState.Inactive ||
            Selected is not { } server || string.IsNullOrWhiteSpace(_invite.Password)) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => WindowsDeviceKey.OpenViewer(server) };
            await client.Redeem(_invite.Password, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            _invite.Clear();
            SetStatus("Directory.Activated");
        }
        catch (AuthenticationException) { if (!cancellation.IsCancellationRequested) SetStatus("Directory.InviteRejected"); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
        if (!cancellation.IsCancellationRequested) RefreshAccessStatus();
    }

    private async Task ApproveAsync()
    {
        if (_operation is not null || Selected is not { } server) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("Directory.CheckingEndpoint");
        UpdateControls();
        try
        {
            using var client = new DeviceDirectoryClient(server) { OpenViewerKey = () => WindowsDeviceKey.OpenViewer(server) };
            bool ok = await client.RequestApproval(item =>
            {
                if (cancellation.IsCancellationRequested) return;
                _fingerprint.Text = item.Code + Environment.NewLine + item.Fingerprint;
                _fingerprint.Visibility = Visibility.Visible;
                _fingerprint.BringIntoView();
                SetStatus("Directory.AdminWaiting");
                OpenAdmin(approval: true);
            }, cancellation.Token);
            if (!cancellation.IsCancellationRequested)
                SetStatus(ok ? "Directory.AdminDone" : "Directory.AdminDenied");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            AuthenticationException or CryptographicException or JsonException or FormatException or OperationCanceledException)
        { if (!cancellation.IsCancellationRequested) SetStatus("Directory.Unavailable"); }
        finally
        {
            _operation = null;
            _fingerprint.Visibility = Visibility.Collapsed;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
        if (!cancellation.IsCancellationRequested) RefreshAccessStatus();
    }

    private void OpenAdmin(bool approval = false)
    {
        if (Selected is not { } server) return;
        var page = ViewerAccess.AdminPage(_customAdmin.IsChecked == true ? _management.Text : server.Origin.AbsoluteUri, approval);
        if (page is null) { SetStatus("Directory.InvalidSettings"); return; }
        try
        {
            Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
            DirectoryPreferences.RememberAdmin(server, page);
        }
        catch (Exception error) when (error is Win32Exception or IOException or SecurityException or UnauthorizedAccessException)
        { SetStatus("Directory.Unavailable"); }
    }

    private async Task RemoveAsync()
    {
        if (_operation is not null || _forgetServer is null || Selected is not { } server) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetStatus("");
        UpdateControls();
        try
        {
            bool removed = await _forgetServer(server);
            if (!removed)
            {
                SetStatus("Directory.ServerInUse");
                return;
            }
            _servers.RemoveAll(item => DeviceDirectoryCatalog.Same(item, server));
            _confirmed.Remove(Key(server));
            _observed.Remove(Key(server));
            _selected = null;
            if (_editorMode)
            {
                _closeAction?.Invoke();
                return;
            }
            ShowPage(Page.List);
            FocusServerRow();
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error))
        {
            if (!cancellation.IsCancellationRequested) SetStatus("Directory.SaveFailed");
        }
        finally
        {
            _operation = null;
            if (!cancellation.IsCancellationRequested) UpdateControls();
        }
    }
}
