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
internal sealed partial class RelayServersWindow : Window
{
    private readonly List<DeviceDirectorySettings> _servers = [];
    private readonly Func<DeviceDirectorySettings, Task> _rememberServer;
    private readonly Func<DeviceDirectorySettings, Task<bool>>? _forgetServer;
    private readonly Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>> _queryAccessStatus;
    private readonly ComboBox _picker = new() { MinHeight = 32 };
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
    private CancellationTokenSource? _operation, _accessQuery;
    private ViewerAccessState? _lastAccessState;
    private bool _accessChecking, _updatingPicker;

    internal RelayServersWindow(Window owner, IEnumerable<DeviceDirectorySettings> servers,
        DeviceDirectorySettings? selected,
        Func<DeviceDirectorySettings, Task> rememberServer,
        Func<DeviceDirectorySettings, Task<bool>>? forgetServer = null,
        Func<DeviceDirectorySettings, CancellationToken, Task<ViewerAccessState?>>? accessStatus = null)
    {
        _rememberServer = rememberServer;
        _forgetServer = forgetServer;
        _queryAccessStatus = accessStatus ?? DirectoryAccess.StatusAsync;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/RelaxDesk.Viewer;component/Themes/ModernTheme.xaml", UriKind.Relative)
        });
        SetResourceReference(BackgroundProperty, "AppBackground");
        SetResourceReference(ForegroundProperty, "ControlText");
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        LocalizedText.Bind(this, nameof(Title), "Directory.ServerManagerTitle");
        var content = new StackPanel { Margin = new(20) };
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _servers.AddRange(DeviceDirectoryCatalog.Merge(servers));

        var pickerLabel = LocalizedText.Bind(new Label { Target = _picker, Margin = new(0, 5, 0, 0) },
            nameof(Content), "Directory.SavedServers");
        content.Children.Add(pickerLabel);
        content.Children.Add(_picker);
        var accessRow = new DockPanel();
        _refresh = ActionButton("Directory.RefreshAccess");
        _refresh.Margin = new Thickness(8, 8, 0, 0);
        DockPanel.SetDock(_refresh, Dock.Right);
        accessRow.Children.Add(_refresh);
        accessRow.Children.Add(_accessStatus);
        content.Children.Add(accessRow);

        var addExpander = LocalizedText.Bind(new Expander
        {
            IsExpanded = _servers.Count == 0, Margin = new(0, 14, 0, 0)
        }, "Header", "Directory.AddServer");
        var addPanel = new StackPanel { Margin = new(0, 8, 0, 0) };
        Field(addPanel, _origin, "Directory.Origin");
        addPanel.Children.Add(LocalizedText.Bind(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0)
        }, nameof(TextBlock.Text), "Directory.AutoId"));
        LocalizedText.Bind(_useSystemProxy, nameof(Content), "Directory.UseSystemProxy");
        addPanel.Children.Add(_useSystemProxy);
        _add = ActionButton("Directory.AddServerAction");
        addPanel.Children.Add(_add);
        addExpander.Content = addPanel;
        content.Children.Add(addExpander);

        Field(content, _invite, "Directory.Invite");
        _activate = ActionButton("Directory.Activate");
        content.Children.Add(_activate);

        var adminExpander = LocalizedText.Bind(new Expander { Margin = new(0, 14, 0, 0) },
            "Header", "Directory.AdminTitle");
        var adminPanel = new StackPanel { Margin = new(0, 8, 0, 0) };
        LocalizedText.Bind(_customAdmin, nameof(Content), "Directory.CustomAdmin");
        adminPanel.Children.Add(_customAdmin);
        Field(_managementPanel, _management, "Directory.AdminOrigin");
        adminPanel.Children.Add(_managementPanel);
        _openAdmin = ActionButton("Directory.AdminOpen");
        _approve = ActionButton("Directory.AdminApprove");
        adminPanel.Children.Add(_openAdmin);
        adminPanel.Children.Add(_approve);
        adminExpander.Content = adminPanel;
        content.Children.Add(adminExpander);

        content.Children.Add(_fingerprint);
        content.Children.Add(_status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _remove = forgetServer is null ? null : ActionButton("Directory.RemoveServer");
        if (_remove is not null) actions.Children.Add(_remove);
        var close = ActionButton("Common.Close");
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        actions.Children.Add(close);
        content.Children.Add(actions);

        _picker.SelectionChanged += (_, _) =>
        {
            if (_updatingPicker) return;
            ApplyServer();
        };
        _customAdmin.Checked += (_, _) => _managementPanel.Visibility = Visibility.Visible;
        _customAdmin.Unchecked += (_, _) => _managementPanel.Visibility = Visibility.Collapsed;
        _add.Click += async (_, _) => await AddServerAsync();
        _refresh.Click += (_, _) => RefreshAccessStatus();
        _activate.Click += async (_, _) => await ActivateAsync();
        _openAdmin.Click += (_, _) => OpenAdmin();
        _approve.Click += async (_, _) => await ApproveAsync();
        if (_remove is not null) _remove.Click += async (_, _) => await RemoveAsync();
        Loaded += (_, _) => RefreshAccessStatus();
        Activated += (_, _) =>
        {
            if (IsLoaded) RefreshAccessStatus();
        };
        Closed += (_, _) =>
        {
            _operation?.Cancel();
            _accessQuery?.Cancel();
        };

        BindServers(selected);
        ApplyServer();
    }

    private DeviceDirectorySettings? Selected =>
        _picker.SelectedItem is ComboBoxItem { Tag: DeviceDirectorySettings server } ? server : null;

    private void BindServers(DeviceDirectorySettings? selected)
    {
        _updatingPicker = true;
        _picker.Items.Clear();
        foreach (var server in _servers)
            _picker.Items.Add(new ComboBoxItem
            {
                Tag = server,
                Content = new TextBlock { Text = $"{server.Origin.AbsoluteUri}\n{server.ServerId:D}", TextWrapping = TextWrapping.Wrap }
            });
        int index = selected is null ? -1 : _servers.FindIndex(server => DeviceDirectoryCatalog.Same(server, selected));
        _picker.SelectedIndex = index >= 0 ? index : (_servers.Count > 0 ? 0 : -1);
        _updatingPicker = false;
    }

    private void ApplyServer()
    {
        _accessQuery?.Cancel();
        _accessQuery = null;
        _accessChecking = false;
        _lastAccessState = null;
        _accessStatus.Text = "";
        _fingerprint.Text = "";
        _fingerprint.Visibility = Visibility.Collapsed;
        _status.Text = "";
        if (Selected is { } server)
        {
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

    private static Button ActionButton(string key) => LocalizedText.Bind(
        new Button { MinWidth = 90, Padding = new(10, 4, 10, 4), Margin = new(0, 8, 6, 0) }, nameof(Content), key);

    private void SetStatus(string key) => LocalizedText.Bind(_status, nameof(TextBlock.Text), key);

    private void UpdateControls()
    {
        bool idle = _operation is null;
        var selected = Selected;
        bool activation = selected is not null && !_accessChecking &&
            _lastAccessState is not (ViewerAccessState.Active or ViewerAccessState.Revoked);
        _picker.IsEnabled = idle;
        _origin.IsEnabled = _useSystemProxy.IsEnabled = _add.IsEnabled = idle;
        _invite.IsEnabled = _activate.IsEnabled = idle && activation;
        _customAdmin.IsEnabled = _management.IsEnabled = idle && selected is not null;
        _openAdmin.IsEnabled = _approve.IsEnabled = _refresh.IsEnabled = idle && selected is not null;
        if (_remove is not null) _remove.IsEnabled = idle && selected is not null;
    }

    private void RefreshAccessStatus()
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
        _ = QueryAccessAsync(server, cancellation);
    }

    private async Task QueryAccessAsync(DeviceDirectorySettings server, CancellationTokenSource cancellation)
    {
        try
        {
            var state = await _queryAccessStatus(server, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (Selected is not { } current || !DeviceDirectoryCatalog.Same(current, server)) return;
            _lastAccessState = state;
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
            if (!cancellation.IsCancellationRequested)
            {
                _lastAccessState = null;
                _accessStatus.Text = Strings.Get("Directory.ServerChanged");
            }
        }
        catch (Exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                _lastAccessState = null;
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
            if (!ConfirmServer(found)) { SetStatus("Directory.ServerDeclined"); return; }
            try { await _rememberServer(found); }
            catch (Exception error) when (ComputerLibrary.StorageError(error))
            { SetStatus("Directory.SaveFailed"); return; }
            var servers = DeviceDirectoryCatalog.Merge(new DeviceDirectorySettings?[] { found }.Concat(_servers));
            _servers.Clear();
            _servers.AddRange(servers);
            _origin.Clear();
            BindServers(found);
            ApplyServer();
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
        MessageBox.Show(this, Strings.Format("Directory.CertificatePrompt", origin.AbsoluteUri, certificate.Sha256,
            certificate.NotBefore.ToString("g"), certificate.NotAfter.ToString("g")),
            Strings.Get("Directory.CertificateTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning,
            MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private bool ConfirmServer(DeviceDirectorySettings server) =>
        MessageBox.Show(this, Strings.Format("Directory.ConfirmServer", server.Origin.AbsoluteUri, server.ServerId.ToString("D")),
            Strings.Get("Directory.Title"), MessageBoxButton.OKCancel, MessageBoxImage.Question,
            MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private async Task ActivateAsync()
    {
        if (_operation is not null || Selected is not { } server) return;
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
            BindServers(null);
            ApplyServer();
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
