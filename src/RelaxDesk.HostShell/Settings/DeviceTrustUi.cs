using System.Net;
using RelaxDesk.Windows;
using RelaxDesk.SharedUI;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    readonly DeviceTrustStore _deviceTrust;
    CheckBox RememberDevice => _consent.RememberDevice;
    readonly HostTrustedDevices _trustedDeviceSettings = new();
    ListBox TrustedDevices => _trustedDeviceSettings.Devices;
    Button ForgetDevice => _trustedDeviceSettings.Forget;
    Button RememberConnectedDevice => _trustedDeviceSettings.RememberConnected;
    TextBlock TrustNotice => _trustedDeviceSettings.Notice;
    string[] _trusted = [];
    Dictionary<string, TrustedDevice> _trustedDetails = new(StringComparer.Ordinal);
    string? _activeDeviceAddress, _activeDevicePlatform;
    internal sealed record TrustedDeviceChoice(string Fingerprint, string Label);
    readonly HashSet<string> _revokedDuringRun = new(StringComparer.Ordinal);
    string? _activeDeviceFingerprint;
    bool _trustBusy, _trustLoaded;

    void ConfigureDeviceTrust()
    {
        _trustedDeviceSettings.ClearTrusted.Click += async (_, _) =>
        {
            if (Host.Running || RestartPending)
            {
                TrustNotice.Text = Strings.Get("Admission.StopBeforeTotpSettings");
                return;
            }
            if (MessageBox.Show(Strings.Get("Admission.ClearTrustedDevices"), Strings.Get("Admission.Authentication"),
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            try { SetTrusted(await _deviceTrust.Clear()); }
            catch (Exception error) when (IsTrustStorageError(error))
            { TrustNotice.Text = Strings.Get("Admission.TotpSaveFailed"); }
        };
        TrustedDevices.SelectionChanged += (_, _) => ForgetDevice.IsEnabled = !_trustBusy && TrustedDevices.SelectedItem is ListBoxItem;
        ForgetDevice.Click += async (_, _) =>
        {
            if (TrustedDevices.SelectedItem is ListBoxItem { Tag: string fingerprint }) await RevokeDevice(fingerprint);
        };
        RememberConnectedDevice.Click += async (_, _) =>
        {
            if (RememberConnectedDevice.IsEnabled && _activeDeviceFingerprint is { } fingerprint)
            {
                RememberConnectedDevice.IsEnabled = false;
                await SaveDeviceTrust(fingerprint);
                UpdateConnectedDeviceTrust();
            }
        };
        Loaded += async (_, _) => await LoadDeviceTrust();
    }

    void UpdateConnectedDeviceTrust() => RememberConnectedDevice.IsEnabled = _nativeApproval && _activeInput && _trustLoaded &&
        !_trustBusy && _displayedSessionId is not null && _activeDeviceFingerprint is { } fingerprint && !_trusted.Contains(fingerprint);

    async Task LoadDeviceTrust(HostEvent? approved = null)
    {
        try
        {
            var entries = approved?.DeviceFingerprint is { } fingerprint && !_revokedDuringRun.Contains(fingerprint)
                ? await _deviceTrust.UpdateDetails(fingerprint, ParseClientAddress(approved.Address)?.ToString(), approved.ClientPlatform)
                : await _deviceTrust.LoadDevices();
            _trustedDetails = entries.ToDictionary(entry => entry.Fingerprint, StringComparer.Ordinal);
            SetTrusted(entries.Select(entry => entry.Fingerprint).ToArray());
        }
        catch (Exception error) when (IsTrustStorageError(error)) { deviceOverview.Text = TrustNotice.Text = Strings.Get("Ui.DeviceTrustUi.Text291"); }
        finally { _trustLoaded = true; }
    }

    void SetTrusted(string[] entries)
    {
        _trusted = entries;
        UpdateLockedAccessDevices();
        LocalizedText.Bind(deviceOverview,"Text","Ui.DeviceTrustUi.Text194",entries.Length);
        string? selected = (TrustedDevices.SelectedItem as ListBoxItem)?.Tag as string;
        TrustedDevices.Items.Clear();
        foreach (var entry in entries)
        {
            var description = TrustedDeviceLabel(entry);
            var row = new StackPanel { Margin = new(2, 3, 2, 3) };
            row.Children.Add(new TextBlock { Text = description, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var item = new ListBoxItem { Tag = entry, Content = row, ToolTip = entry };
            TrustedDevices.Items.Add(item);
            if (entry == selected) TrustedDevices.SelectedItem = item;
        }
    }

    string TrustedDeviceLabel(string fingerprint)
    {
        _trustedDetails.TryGetValue(fingerprint, out var device);
        return Strings.Format("Host.Device.Row", FormatClientPlatform(device?.Platform), FormatClientAddress(device?.Address), fingerprint[^8..]);
    }

    static string FormatClientPlatform(string? value) =>
        value is "Windows" or "Android" ? value : Strings.Get("Host.Device.UnknownPlatform");

    static IPAddress? ParseClientAddress(string? endpoint)
    {
        if (endpoint is null) return null;
        if (!IPAddress.TryParse(endpoint, out var address) && IPEndPoint.TryParse(endpoint, out var peerEndpoint))
            address = peerEndpoint.Address;
        return address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;
    }

    static string FormatClientAddress(string? address) => ParseClientAddress(address) switch
    {
        null => Strings.Get("Host.Device.UnknownAddress"),
        var source when IPAddress.IsLoopback(source) => Strings.Get("Host.Device.LocalSource"),
        var source => source.ToString()
    };

    void SetConnectionDevice(HostEvent change)
    {
        _activeDeviceAddress = ParseClientAddress(change.Address)?.ToString();
        _activeDevicePlatform = change.ClientPlatform;
    }

    void ApplyDeviceTrust(HostEvent requestEvent)
    {
        _activeDeviceFingerprint = (requestEvent.FullControl || requestEvent.PasswordLogin) && DeviceTrustStore.IsFingerprint(requestEvent.DeviceFingerprint)
            ? requestEvent.DeviceFingerprint : null;
        SetConnectionDevice(requestEvent);
        RememberDevice.IsChecked = false;
        bool known = _activeDeviceFingerprint is { } fingerprint && KnownDevice(fingerprint);
        RememberDevice.Visibility = _activeDeviceFingerprint is not null && !known ? Visibility.Visible : Visibility.Collapsed;
        if (known && !requestEvent.PasswordLogin) Peer.Text += Environment.NewLine + Strings.Get("Ui.DeviceTrustUi.Text195");
    }

    bool KnownDevice(string fingerprint) => _trustLoaded && !_trustBusy &&
        !_revokedDuringRun.Contains(fingerprint) && _trusted.Contains(fingerprint);

    string? CaptureDeviceTrust(bool accepted) =>
        accepted && _trustLoaded && !_trustBusy && RememberDevice.IsChecked == true ? _activeDeviceFingerprint : null;

    async Task SaveDeviceTrust(string fingerprint)
    {
        _trustBusy = true;
        ForgetDevice.IsEnabled = false;
        try
        {
            await _deviceTrust.Save(fingerprint, _activeDeviceAddress, _activeDevicePlatform);
            await LoadDeviceTrust();
            _revokedDuringRun.Remove(fingerprint);
            LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text193");
        }
        catch (Exception error) when (IsTrustStorageError(error)) { LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text341"); }
        finally { _trustBusy = false; ForgetDevice.IsEnabled = TrustedDevices.SelectedItem is ListBoxItem; }
    }

    async Task RevokeDevice(string fingerprint)
    {
        if (_trustBusy) return;
        _revokedDuringRun.Add(fingerprint);
        _trustBusy = true;
        ForgetDevice.IsEnabled = false;
        try
        {
            await Host.RevokeDevice(fingerprint);
            if (fingerprint == _activeDeviceFingerprint && _displayedSessionId is { } active)
            {
                RememberDevice.IsChecked = false;
                Allow.IsEnabled = Deny.IsEnabled = false;
                await Host.Disconnect(active);
            }
            SetTrusted(await _deviceTrust.Remove(fingerprint));
            _trustedDetails.Remove(fingerprint);
            _revokedDuringRun.Remove(fingerprint);
            LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text219");
        }
        catch (Exception error) when (IsTrustStorageError(error)) { LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text339"); }
        finally { _trustBusy = false; ForgetDevice.IsEnabled = TrustedDevices.SelectedItem is ListBoxItem; }
    }

    static bool IsTrustStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException;
}
