using System.Net;
using RelaxDesk.Windows;
using RelaxDesk.SharedUI;
using RelaxDesk.Core.Localization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace RelaxDesk.HostShell;

internal sealed partial class HostWindow
{
    readonly DeviceTrustStore deviceTrust;
    CheckBox rememberDevice => consent.RememberDevice;
    readonly HostTrustedDevices trustedDeviceSettings = new();
    ListBox trustedDevices => trustedDeviceSettings.Devices;
    Button forgetDevice => trustedDeviceSettings.Forget;
    Button rememberConnectedDevice => trustedDeviceSettings.RememberConnected;
    TextBlock trustNotice => trustedDeviceSettings.Notice;
    string[] trusted = [];
    Dictionary<string, TrustedDevice> trustedDetails = new(StringComparer.Ordinal);
    string? activeDeviceAddress, activeDevicePlatform;
    internal sealed record TrustedDeviceChoice(string Fingerprint, string Label);
    readonly HashSet<string> revokedDuringRun = new(StringComparer.Ordinal);
    string? activeDeviceFingerprint;
    bool trustBusy, trustLoaded;

    void ConfigureDeviceTrust()
    {
        trustedDeviceSettings.Authenticator.Click += (_, _) => ChangeAuthenticator();
        Loaded += (_, _) => RefreshAuthenticator();
        trustedDeviceSettings.ClearTrusted.Click += async (_, _) =>
        {
            if (Host.Running || RestartPending)
            {
                trustNotice.Text = Strings.Get("Admission.StopBeforeTotpSettings");
                return;
            }
            if (MessageBox.Show(Strings.Get("Admission.ClearTrustedDevices"), Strings.Get("Admission.Authentication"),
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            try { SetTrusted(await deviceTrust.Clear()); }
            catch (Exception error) when (IsTrustStorageError(error))
            { trustNotice.Text = Strings.Get("Admission.TotpSaveFailed"); }
        };
        trustedDevices.SelectionChanged += (_, _) => forgetDevice.IsEnabled = !trustBusy && trustedDevices.SelectedItem is ListBoxItem;
        forgetDevice.Click += async (_, _) =>
        {
            if (trustedDevices.SelectedItem is ListBoxItem { Tag: string fingerprint }) await RevokeDevice(fingerprint);
        };
        rememberConnectedDevice.Click += async (_, _) =>
        {
            if (rememberConnectedDevice.IsEnabled && activeDeviceFingerprint is { } fingerprint)
            {
                rememberConnectedDevice.IsEnabled = false;
                await SaveDeviceTrust(fingerprint);
                UpdateConnectedDeviceTrust();
            }
        };
        Loaded += async (_, _) => await LoadDeviceTrust();
    }

    void UpdateConnectedDeviceTrust() => rememberConnectedDevice.IsEnabled = nativeApproval && activeInput && trustLoaded &&
        !trustBusy && displayedSessionId is not null && activeDeviceFingerprint is { } fingerprint && !trusted.Contains(fingerprint);

    async Task LoadDeviceTrust(HostEvent? approved = null)
    {
        try
        {
            var entries = approved?.DeviceFingerprint is { } fingerprint && !revokedDuringRun.Contains(fingerprint)
                ? await deviceTrust.UpdateDetails(fingerprint, ParseClientAddress(approved.Address)?.ToString(), approved.ClientPlatform)
                : await deviceTrust.LoadDevices();
            trustedDetails = entries.ToDictionary(entry => entry.Fingerprint, StringComparer.Ordinal);
            SetTrusted(entries.Select(entry => entry.Fingerprint).ToArray());
        }
        catch (Exception error) when (IsTrustStorageError(error)) { deviceOverview.Text = trustNotice.Text = Strings.Get("Ui.DeviceTrustUi.Text291"); }
        finally { trustLoaded = true; }
    }

    void SetTrusted(string[] entries)
    {
        trusted = entries;
        UpdateLockedAccessDevices();
        LocalizedText.Bind(deviceOverview,"Text","Ui.DeviceTrustUi.Text194",entries.Length);
        string? selected = (trustedDevices.SelectedItem as ListBoxItem)?.Tag as string;
        trustedDevices.Items.Clear();
        foreach (var entry in entries)
        {
            var description = TrustedDeviceLabel(entry);
            var row = new StackPanel { Margin = new(2, 3, 2, 3) };
            row.Children.Add(new TextBlock { Text = description, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var item = new ListBoxItem { Tag = entry, Content = row, ToolTip = entry };
            trustedDevices.Items.Add(item);
            if (entry == selected) trustedDevices.SelectedItem = item;
        }
    }

    string TrustedDeviceLabel(string fingerprint)
    {
        trustedDetails.TryGetValue(fingerprint, out var device);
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
        activeDeviceAddress = ParseClientAddress(change.Address)?.ToString();
        activeDevicePlatform = change.ClientPlatform;
    }

    void ApplyDeviceTrust(HostEvent requestEvent)
    {
        activeDeviceFingerprint = (requestEvent.FullControl || requestEvent.PasswordLogin) && DeviceTrustStore.IsFingerprint(requestEvent.DeviceFingerprint)
            ? requestEvent.DeviceFingerprint : null;
        SetConnectionDevice(requestEvent);
        rememberDevice.IsChecked = false;
        bool known = activeDeviceFingerprint is { } fingerprint && KnownDevice(fingerprint);
        rememberDevice.Visibility = activeDeviceFingerprint is not null && !known ? Visibility.Visible : Visibility.Collapsed;
        if (known && !requestEvent.PasswordLogin) peer.Text += Environment.NewLine + Strings.Get("Ui.DeviceTrustUi.Text195");
    }

    bool KnownDevice(string fingerprint) => trustLoaded && !trustBusy &&
        !revokedDuringRun.Contains(fingerprint) && trusted.Contains(fingerprint);

    string? CaptureDeviceTrust(bool accepted) =>
        accepted && trustLoaded && !trustBusy && rememberDevice.IsChecked == true ? activeDeviceFingerprint : null;

    async Task SaveDeviceTrust(string fingerprint)
    {
        trustBusy = true;
        forgetDevice.IsEnabled = false;
        try
        {
            await deviceTrust.Save(fingerprint, activeDeviceAddress, activeDevicePlatform);
            await LoadDeviceTrust();
            revokedDuringRun.Remove(fingerprint);
            LocalizedText.Bind(trustNotice,"Text","Ui.DeviceTrustUi.Text193");
        }
        catch (Exception error) when (IsTrustStorageError(error)) { LocalizedText.Bind(trustNotice,"Text","Ui.DeviceTrustUi.Text341"); }
        finally { trustBusy = false; forgetDevice.IsEnabled = trustedDevices.SelectedItem is ListBoxItem; }
    }

    async Task RevokeDevice(string fingerprint)
    {
        if (trustBusy) return;
        revokedDuringRun.Add(fingerprint);
        trustBusy = true;
        forgetDevice.IsEnabled = false;
        try
        {
            await Host.RevokeDevice(fingerprint);
            if (fingerprint == activeDeviceFingerprint && displayedSessionId is { } active)
            {
                rememberDevice.IsChecked = false;
                allow.IsEnabled = deny.IsEnabled = false;
                await Host.Disconnect(active);
            }
            SetTrusted(await deviceTrust.Remove(fingerprint));
            trustedDetails.Remove(fingerprint);
            revokedDuringRun.Remove(fingerprint);
            LocalizedText.Bind(trustNotice,"Text","Ui.DeviceTrustUi.Text219");
        }
        catch (Exception error) when (IsTrustStorageError(error)) { LocalizedText.Bind(trustNotice,"Text","Ui.DeviceTrustUi.Text339"); }
        finally { trustBusy = false; forgetDevice.IsEnabled = trustedDevices.SelectedItem is ListBoxItem; }
    }

    static bool IsTrustStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException;
}
