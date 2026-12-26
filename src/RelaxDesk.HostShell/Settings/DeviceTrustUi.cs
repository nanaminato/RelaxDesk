using RelaxDesk.SharedUI;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;
using RelaxDesk.HostShell.Hosting;
using RelaxDesk.HostShell.Settings;

namespace RelaxDesk.HostShell.Connection;

internal sealed partial class HostWindow
{
    private readonly DeviceTrustStore _deviceTrust;
    private readonly HostTrustedDevices _trustedDeviceSettings = new();
    private ListBox TrustedDevices => _trustedDeviceSettings.Devices;
    private Button ForgetDevice => _trustedDeviceSettings.Forget;
    private Button RememberConnectedDevice => _trustedDeviceSettings.RememberConnected;
    private TextBlock TrustNotice => _trustedDeviceSettings.Notice;
    private string[] _trusted = [];
    private Dictionary<string, TrustedDevice> _trustedDetails = new(StringComparer.Ordinal);
    private string? _activeDeviceAddress, _activeDevicePlatform;
    internal sealed record TrustedDeviceChoice(string Fingerprint, string Label);

    private readonly HashSet<string> _revokedDuringRun = new(StringComparer.Ordinal);
    private string? _activeDeviceFingerprint;
    private bool _trustBusy, _trustLoaded;

    private void ConfigureDeviceTrust()
    {
        _trustedDeviceSettings.ClearTrusted.Click += async (_, _) =>
        {
            if (Host.Running || RestartPending)
            {
                TrustNotice.Text = Strings.Get("Admission.StopBeforeTotpSettings");
                return;
            }
            if (!FluentDialog.Confirm(this, Strings.Get("Admission.ClearTrustedDevices"), Strings.Get("Admission.Authentication"),
                tone: FluentDialogTone.Warning, destructive: true)) return;
            try { if (await CanChangeBootTrust(null, TrustNotice)) SetTrusted(await _deviceTrust.Clear()); }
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
            if (_activeInput && !Host.Pending && CanTrustDevice() && _activeDeviceFingerprint is { } fingerprint)
                await SaveDeviceTrust(fingerprint);
        };
        Loaded += async (_, _) => await LoadDeviceTrust();
    }

    private bool CanTrustDevice() =>
        _trustLoaded && !_trustBusy && _displayedSessionId is { } id && Host.SessionId == id &&
        _activeDeviceFingerprint is { } fingerprint && DeviceTrustStore.IsFingerprint(fingerprint) &&
        !_trusted.Contains(fingerprint) && !_revokedDuringRun.Contains(fingerprint);

    private void UpdateConnectedDeviceTrust()
    {
        bool available = CanTrustDevice();
        AllowAndRemember.IsEnabled = available && Host.Pending && !_activeInput && Allow.IsEnabled;
        RememberConnectedDevice.IsEnabled = available && !Host.Pending && _activeInput;
    }

    private async Task LoadDeviceTrust(HostEvent? approved = null)
    {
        _trustLoaded = false;
        UpdateConnectedDeviceTrust();
        try
        {
            var entries = approved?.DeviceFingerprint is { } fingerprint && !_revokedDuringRun.Contains(fingerprint)
                ? await _deviceTrust.UpdateDetails(fingerprint, ParseClientAddress(approved.Address)?.ToString(), approved.ClientPlatform)
                : await _deviceTrust.LoadDevices();
            _trustedDetails = entries.ToDictionary(entry => entry.Fingerprint, StringComparer.Ordinal);
            SetTrusted(entries.Select(entry => entry.Fingerprint).ToArray());
            _trustLoaded = true;
        }
        catch (Exception error) when (IsTrustStorageError(error)) { deviceOverview.Text = TrustNotice.Text = Strings.Get("Ui.DeviceTrustUi.Text291"); }
        finally { UpdateConnectedDeviceTrust(); }
    }

    private void SetTrusted(string[] entries)
    {
        _trusted = entries;
        UpdateLockedAccessDevices();
        LocalizedText.Bind<TextBlock>(deviceOverview,"Text","Ui.DeviceTrustUi.Text194",entries.Length);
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

    private string TrustedDeviceLabel(string fingerprint)
    {
        _trustedDetails.TryGetValue(fingerprint, out var device);
        return Strings.Format("Host.Device.Row", FormatClientPlatform(device?.Platform), FormatClientAddress(device?.Address), fingerprint[^8..]);
    }

    private static string FormatClientPlatform(string? value) =>
        value is "Windows" or "Android" ? value : Strings.Get("Host.Device.UnknownPlatform");

    private static IPAddress? ParseClientAddress(string? endpoint)
    {
        if (endpoint is null) return null;
        if (!IPAddress.TryParse(endpoint, out var address) && IPEndPoint.TryParse(endpoint, out var peerEndpoint))
            address = peerEndpoint.Address;
        return address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;
    }

    private static string FormatClientAddress(string? address) => ParseClientAddress(address) switch
    {
        null => Strings.Get("Host.Device.UnknownAddress"),
        var source when IPAddress.IsLoopback(source) => Strings.Get("Host.Device.LocalSource"),
        var source => source.ToString()
    };

    private void SetConnectionDevice(HostEvent change)
    {
        _activeDeviceAddress = ParseClientAddress(change.Address)?.ToString();
        _activeDevicePlatform = change.ClientPlatform;
    }

    private void ApplyDeviceTrust(HostEvent requestEvent)
    {
        _activeDeviceFingerprint = (requestEvent.FullControl || requestEvent.PasswordLogin) && DeviceTrustStore.IsFingerprint(requestEvent.DeviceFingerprint)
            ? requestEvent.DeviceFingerprint : null;
        SetConnectionDevice(requestEvent);
        bool known = _activeDeviceFingerprint is { } fingerprint && KnownDevice(fingerprint);
        AllowAndRemember.Visibility = _activeDeviceFingerprint is not null && !known ? Visibility.Visible : Visibility.Collapsed;
        if (known && !requestEvent.PasswordLogin) Peer.Text += Environment.NewLine + Strings.Get("Ui.DeviceTrustUi.Text195");
    }

    private bool KnownDevice(string fingerprint) => _trustLoaded && !_trustBusy &&
                                                    !_revokedDuringRun.Contains(fingerprint) && _trusted.Contains(fingerprint);

    private async Task SaveDeviceTrust(string fingerprint)
    {
        _trustBusy = true;
        UpdateConnectedDeviceTrust();
        ForgetDevice.IsEnabled = false;
        try
        {
            await _deviceTrust.Save(fingerprint, _activeDeviceAddress, _activeDevicePlatform);
            await LoadDeviceTrust();
            _revokedDuringRun.Remove(fingerprint);
            LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text193");
        }
        catch (Exception error) when (IsTrustStorageError(error)) { LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text341"); }
        finally { _trustBusy = false; ForgetDevice.IsEnabled = TrustedDevices.SelectedItem is ListBoxItem; UpdateConnectedDeviceTrust(); }
    }

    private async Task RevokeDevice(string fingerprint)
    {
        if (_trustBusy) return;
        if (!await CanChangeBootTrust(fingerprint, TrustNotice)) return;
        _revokedDuringRun.Add(fingerprint);
        _trustBusy = true;
        UpdateConnectedDeviceTrust();
        ForgetDevice.IsEnabled = false;
        try
        {
            await Host.RevokeDevice(fingerprint);
            if (fingerprint == _activeDeviceFingerprint && _displayedSessionId is { } active)
            {
                _activeDeviceFingerprint = null;
                Allow.IsEnabled = Deny.IsEnabled = false;
                await Host.Disconnect(active);
            }
            SetTrusted(await _deviceTrust.Remove(fingerprint));
            _trustedDetails.Remove(fingerprint);
            _revokedDuringRun.Remove(fingerprint);
            LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text219");
        }
        catch (Exception error) when (IsTrustStorageError(error)) { LocalizedText.Bind(TrustNotice,"Text","Ui.DeviceTrustUi.Text339"); }
        finally { _trustBusy = false; ForgetDevice.IsEnabled = TrustedDevices.SelectedItem is ListBoxItem; UpdateConnectedDeviceTrust(); }
    }

    private static bool IsTrustStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException;
}
