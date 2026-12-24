using System.ComponentModel;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Session.Deployment;
using RelaxDesk.SharedUI;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private sealed record AccessRow(CheckBox Selected, ComboBox Duration, DateTimeOffset? Original);
    private readonly Dictionary<string, AccessRow> _accessRows = new();
    private Guid? _editingAccess;
    private string? _rowSignature;
    private bool _updatingAccess;
    private readonly DispatcherTimer _accessClock = new() { Interval = TimeSpan.FromSeconds(10) };

    private void ConfigureUnattended()
    {
        serviceSettings.OpenAccess.Click += (_, _) => settingsCatAccess.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        accessLink.Click += (_, _) => settingsCatAccess.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        accessLogin.Click += (_, _) => openLogin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        accessTrust.Click += (_, _) => openDevices.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        accessApply.Click += async (_, _) => await ApplyUnattended();
        accessDisable.Click += async (_, _) =>
        {
            if (!FluentDialog.Confirm(this, Strings.Get("Ua.StopHint"), Strings.Get("Ua.Disable"),
                Strings.Get("Ua.Disable"), destructive: true)) return;
            await ChangeLockedAccess(false);
            accessNotice.Text = ServiceSetupNotice.Text;
            if (_serviceSnapshot?.LockedConsoleEnabled == false && Host.Running) await StopSharing();
        };
        accessCancel.Click += (_, _) => { _rowSignature = null; UpdateLockedAccessControls(); accessNotice.Text = ""; };
        accessCheck.Click += async (_, _) => await CheckUnattended();
        accessPair.Click += async (_, _) => await OpenSharing(true);
        accessResume.Click += async (_, _) => await OpenSharing(false);
        foreach (var box in new[] { accessSignIn, accessRestore, accessLock, accessReconnect, accessRelay })
            box.Click += (_, _) => UpdateAccessOptions();
        _accessClock.Tick += (_, _) =>
        {
            if (_serviceSnapshot?.Boot is not null && settingsGroupAccess.IsVisible)
                RefreshUnattended(!_lockedAccessBusy && !ServiceSetupBusy && !_serviceStatusUnavailable && !_closing);
        };
        Loaded += (_, _) => _accessClock.Start();
        Closed += (_, _) => _accessClock.Stop();
    }

    private async Task OpenSharing(bool pair)
    {
        if (!Host.Running)
        {
            if (_loginVerifierForTests is null && !HasLogin())
            {
                openLogin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!HasLogin()) return;
            }
            if (!FluentDialog.Confirm(this, Strings.Get("Ua.StartHint"), Strings.Get("Host.StartSharing"),
                Strings.Get("Host.StartSharing"))) return;
            if (_serviceSnapshot?.Boot is not null) ServiceRequired = true;
            if (ServiceRequired && !ServiceReady) await ConnectService(SetupBackend.Connect);
            var current = _serviceSnapshot?.Boot;
            await StartSharing(current?.Address, current?.Port);
        }
        if (pair)
        {
            for (int i = 0; i < 60 && Host.Running && _sharingFingerprint is null && !_closing; i++) await Task.Delay(100);
            if (_sharingFingerprint is not null && !_closing) ShowConnectionQr();
            else accessNotice.Text = Strings.Get("Ua.NotListening");
        }
    }

    private static bool HasLogin()
    {
        try { return PasswordLoginSettings.Read() is { IsValid: true }; }
        catch (Exception) { return false; }
    }

    private void RefreshUnattended(bool available)
    {
        BootAccess? profile = _serviceSnapshot?.Boot;
        bool enabled = profile is not null;
        bool busy = !available || _serviceConnecting || _serviceCleaning || _trustBusy || _savingLogin ||
            RestartPending || _checkingInputDeployment || _stoppingSharing;
        accessEditor.IsEnabled = accessCheck.IsEnabled = accessResume.IsEnabled = !busy && !_serviceInspecting;
        accessLogin.IsEnabled = !_lockedAccessBusy;
        accessDisable.Visibility = _serviceSnapshot?.LockedConsoleEnabled == true ? Visibility.Visible : Visibility.Collapsed;
        accessDisable.IsEnabled = available && !_serviceInspecting;
        accessResume.Visibility = Host.Running ? Visibility.Collapsed : Visibility.Visible;
        accessLogin.Visibility = !Host.Running && !enabled ? Visibility.Visible : Visibility.Collapsed;
        bool healthy = _serviceSnapshot is { Installed: true, Startup: 2, State: 4, PendingDelete: false,
            WorkerDeployment: AdminWorkerDeployment.Verified };
        var active = profile?.Members.Count(d => d.Active(DateTimeOffset.UtcNow) && _trusted.Contains(d.Fingerprint)) ?? 0;
        bool startup = false;
        try { startup = profile?.Restore != true || SetupBackend.HasLogonStart(); }
        catch (Exception) { }
        string status = _serviceStatusUnavailable ? "Ui.ServiceSetupUi.Text292" :
            _lockedAccessBusy ? "Host.LockedAccess.Applying" :
            profile is null ? _serviceSnapshot?.LockedConsoleEnabled == true ? "Ua.LockOnly" : "Ua.Off" :
            _serviceSnapshot?.UpgradeRequired == true ? "Ua.Upgrade" :
            !healthy || !startup ? "Ua.Repair" : active == 0 ? "Ua.Expired" :
            !Host.Running ? "Ua.Paused" : !ServiceReady || _sharingFingerprint != profile.Pin ||
                Host.ListeningEndpoint?.Port != profile.Port || ip.Text.Trim() != profile.Address ? "Ua.Repair" :
            profile.Relay is { } relay && CurrentRelay(profile.Pin) != relay ? "Ua.RelayMissing" : "Ua.Ready";
        LocalizedText.Bind(accessStatus, "Text", status);
        if (profile is null)
            LocalizedText.Bind(accessDetails, "Text", _trusted.Length == 0 ? "Ua.First" : "Ua.Setup");
        else
            LocalizedText.Bind(accessDetails, "Text", "Ua.Details", active, profile.Port,
                profile.Relay is { } route ? "ID " + route.DeviceId : Strings.Get("Ua.Lan"));
        LocalizedText.Bind(accessApply, "Content", enabled ? "Ua.Save" : "Ua.Enable");
        var signature = string.Join("|", _trusted.Select(key => key + TrustedDeviceLabel(key))) + LocalizationManager.Current.CurrentLanguageCode;
        bool reset = _rowSignature is null || profile?.Id != _editingAccess;
        if (reset || signature != _rowSignature)
        {
            _rowSignature = signature;
            _editingAccess = profile?.Id;
            if (reset)
            {
                accessSignIn.IsChecked = profile?.SignIn ?? true;
                accessLock.IsChecked = profile?.LockScreen ?? true;
                accessRestore.IsChecked = profile?.Restore ?? true;
                accessReconnect.IsChecked = profile?.Reconnect ?? true;
                accessRelay.IsChecked = profile?.Relay is not null;
            }
            BuildAccessRows(profile, reset);
        }
        UpdateAccessOptions();
    }

    private DeviceRelayTarget? CurrentRelay(string pin) => _directorySettings is { } directory && _publishedDeviceId is { } id
        && _sharingFingerprint == pin ? new(directory with { DisplayName = null }, id, pin) : null;

    private void BuildAccessRows(BootAccess? access, bool reset)
    {
        var old = new Dictionary<string, AccessRow>(_accessRows);
        _accessRows.Clear();
        accessDevices.Children.Clear();
        foreach (string device in _trusted)
        {
            var grant = access?.Members.FirstOrDefault(d => d.Fingerprint == device);
            var draft = reset ? null : old.GetValueOrDefault(device);
            var selected = new CheckBox { IsChecked = draft?.Selected.IsChecked ?? (grant is not null),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = device, Margin = new Thickness(0, 0, 8, 0),
                Content = new TextBlock { Text = TrustedDeviceLabel(device), TextWrapping = TextWrapping.Wrap } };
            selected.SetResourceReference(ForegroundProperty, "ControlText");
            var duration = new ComboBox { MinWidth = 135, MaxWidth = 175, ToolTip = Strings.Get("Ua.Duration") };
            System.Windows.Automation.AutomationProperties.SetName(duration, Strings.Get("Ua.Duration"));
            if (grant?.Expires is { } expiry)
                duration.Items.Add((grant.Active(DateTimeOffset.UtcNow) ? "" : Strings.Get("Ua.Ended") + " ") + expiry.LocalDateTime.ToString("g"));
            foreach (string key in new[] { "Ua.Forever", "Ua.Hour", "Ua.Day", "Ua.Week", "Ua.Month" })
                duration.Items.Add(Strings.Get(key));
            duration.SelectedIndex = draft?.Duration.SelectedIndex ?? 0;
            _accessRows[device] = new(selected, duration, grant?.Expires);
            selected.Click += (_, _) => UpdateAccessOptions();
            duration.SelectionChanged += (_, _) => UpdateAccessOptions();
            var line = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
            DockPanel.SetDock(duration, Dock.Right);
            line.Children.Add(duration);
            line.Children.Add(selected);
            accessDevices.Children.Add(line);
        }
    }

    private AccessDevice[] SelectedAccess(DateTimeOffset now) => _accessRows
        .Where(pair => pair.Value.Selected.IsChecked == true)
        .Select(pair => new AccessDevice(pair.Key,
            (pair.Value.Duration.SelectedIndex - (pair.Value.Original.HasValue ? 1 : 0)) switch
            {
                -1 => pair.Value.Original, 1 => now.AddHours(1), 2 => now.AddDays(1), 3 => now.AddDays(7),
                4 => now.AddDays(30), _ => null
            })).ToArray();

    private void UpdateAccessOptions()
    {
        if (_updatingAccess) return;
        _updatingAccess = true;
        try
        {
            bool signIn = accessSignIn.IsChecked == true;
            bool canReconnect = signIn && accessRestore.IsChecked == true;
            accessReconnect.IsEnabled = canReconnect;
            if (!canReconnect) accessReconnect.IsChecked = false;
            accessRelay.IsEnabled = signIn && (_publishedDeviceId is not null || _serviceSnapshot?.Boot?.Relay is not null);
            if (!signIn) accessRelay.IsChecked = false;
            LocalizedText.Bind(accessRoute, "Text", _publishedDeviceId is null ? "Ua.RouteHint" : "Ua.Route", _publishedDeviceId);
            if (_serviceSnapshot?.UpgradeRequired == true && _serviceSnapshot.Boot is not null)
                LocalizedText.Bind(accessApply, "Content", "Ua.Update");
            foreach (var row in _accessRows.Values) row.Duration.IsEnabled = row.Selected.IsChecked == true;
            var devices = SelectedAccess(DateTimeOffset.UtcNow);
            bool validSelection = devices.Length is > 0 and <= BootAccess.Limit &&
                devices.Any(d => d.Active(DateTimeOffset.UtcNow));
            accessApply.IsEnabled = validSelection && (signIn || accessLock.IsChecked == true || accessRestore.IsChecked == true);
            accessHint.Visibility = accessApply.IsEnabled || _accessRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (accessHint.Visibility == Visibility.Visible)
                LocalizedText.Bind(accessHint, "Text", validSelection ? "Ua.Permission" : "Ua.Selection");
        }
        finally { _updatingAccess = false; }
    }

    private async Task ApplyUnattended(Func<bool>? confirmRestart = null)
    {
        if (!accessApply.IsEnabled || _lockedAccessBusy || ServiceSetupBusy || _closing) return;
        var previous = _serviceSnapshot?.Boot;
        var selected = SelectedAccess(DateTimeOffset.UtcNow);
        if (selected.Length == 0 || previous?.Id != _editingAccess) return;
        if (Host.Running && !(confirmRestart?.Invoke() ?? FluentDialog.Confirm(this, Strings.Get("Ua.Restart"),
            Strings.Get("Ua.Title"), Strings.Get("Ua.Continue")))) return;
        _lockedAccessBusy = true;
        ++_serviceSetupGeneration;
        UpdateServiceControls();
        accessProbe.Visibility = Visibility.Collapsed;
        accessProbe.Text = accessNotice.Text = "";
        try
        {
            string pin = _sharingFingerprint ?? previous?.Pin ?? await Task.Run(BootAccess.ReadExistingPin);
            string address = Host.Running ? ip.Text.Trim() : previous?.Address ?? ip.Text.Trim();
            int number = !Host.Running && previous is not null ? previous.Port :
                int.TryParse(port.Text, out int portNumber) ? portNumber : 0;
            var relay = accessRelay.IsChecked == true ? CurrentRelay(pin) ?? previous?.Relay : null;
            var next = new BootAccess(Guid.NewGuid(), address, number, selected[0].Fingerprint, pin, selected,
                accessSignIn.IsChecked == true, accessLock.IsChecked == true, accessRestore.IsChecked == true,
                accessReconnect.IsChecked == true, relay);
            if (!next.Valid || accessRelay.IsChecked == true && relay is null)
            { accessNotice.Text = Strings.Get("Ua.Invalid"); return; }
            if (relay is not null && !await RelayReady(relay))
            { accessNotice.Text = Strings.Get("Ua.RelayMissing"); return; }
            int code = await SetupBackend.ConfigureAccess(_application, next, previous?.Id);
            if (code == 1223) throw new Win32Exception(code);
            if (code != 0) { accessNotice.Text = Strings.Get("Ua.Failed"); return; }
            if (Host.Running) { await StopSharing(); await Host.Finished; }
            if (!ServiceReady) await DisconnectService();
            ServiceRequired = true;
            await ConnectService(SetupBackend.Connect);
            if (ServiceReady && (await SetupBackend.Inspect()).Boot?.Id == next.Id)
                await StartSharing(address, number, _restartBackend);
            if (!ServiceReady || !Host.Running) accessNotice.Text = Strings.Get("Ua.Repair");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { accessNotice.Text = Strings.Get("Ui.ServiceSetupUi.Text207"); }
        catch (Exception error)
        {
            accessNotice.Text = Strings.Get("Ua.Failed");
            _logs.AppendText($"unattended_setup_failed type={error.GetType().Name} hresult=0x{error.HResult:X8}\n");
        }
        finally
        {
            _lockedAccessBusy = false;
            UpdateServiceControls();
            await InspectServiceInstallation();
        }
    }

    private static async Task<bool> RelayReady(DeviceRelayTarget relay)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = new DeviceDirectoryClient(relay.Directory);
            return await client.SupportsSignInRelay(timeout.Token);
        }
        catch (Exception) { return false; }
    }

    private async Task CheckUnattended()
    {
        accessProbe.Visibility = Visibility.Visible;
        accessProbe.Text = Strings.Get("Host.CheckingSystemService");
        await InspectServiceInstallation();
        if (Host.ListeningEndpoint is not { } ep || _sharingFingerprint is not { } pin)
        { accessProbe.Text = Strings.Get("Ua.NotListening"); return; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            var address = ep.Address.Equals(IPAddress.Any) ? IPAddress.Loopback :
                ep.Address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : ep.Address;
            var result = await HostStatusProtocol.Probe(new(address.ToString(), ep.Port), pin, timeout.Token);
            if (_serviceSnapshot?.Boot?.Relay is { } target && (CurrentRelay(pin) != target || !await RelayReady(target)))
            { accessProbe.Text = Strings.Get("Ua.RelayMissing"); return; }
            accessProbe.Text = Strings.Get(result.Reachable && pin == _sharingFingerprint ? "Ua.ProbeOk" : "Ua.NotListening");
        }
        catch (Exception) { accessProbe.Text = Strings.Get("Ua.NotListening"); }
    }
}
