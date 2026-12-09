using System.Net;
using System.Text.Json;
using Microsoft.Win32;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Localization;

namespace RelaxDesk.Windows.Connection;

public static class PasswordLoginSettings
{
    private const string HostKey = @"Software\RelaxDesk\HostLogin";
    private const string DeviceCredentialKey = @"Software\RelaxDesk\DeviceCredentialsV6";
    private const string ViewerKey = @"Software\RelaxDesk\VerifiedServerPinsV6";

    public static PasswordVerifier? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(HostKey);
        if (key?.GetValue("Verifier") is not string json) return null;
        if (json.Length > 1024 || JsonSerializer.Deserialize<PasswordVerifier>(json) is not { IsValid: true } verifier)
            throw new InvalidDataException(Strings.Get("Ui.PasswordLoginSettings.Text151"));
        return verifier;
    }

    public static void Save(PasswordVerifier verifier)
    {
        using var key = Registry.CurrentUser.CreateSubKey(HostKey);
        key.SetValue("Verifier", JsonSerializer.Serialize(verifier), RegistryValueKind.String);
    }

    public static string? ReadServerPin(string endpoint)
    {
        using var key = Registry.CurrentUser.OpenSubKey(ViewerKey);
        return key?.GetValue(endpoint) as string;
    }

    public static string? ReadDeviceCredential(string endpoint)
    {
        using var key = Registry.CurrentUser.OpenSubKey(DeviceCredentialKey);
        return key?.GetValue(endpoint) is string { Length: <= 800 } credential ? credential : null;
    }

    public static void SaveDeviceCredential(string endpoint, string credential)
    {
        if (credential.Length is < 16 or > 800) throw new ArgumentException("Invalid device credential", nameof(credential));
        using var key = Registry.CurrentUser.CreateSubKey(DeviceCredentialKey);
        key.SetValue(endpoint, credential, RegistryValueKind.String);
    }

    public static void SaveServerPin(string endpoint, string? pin)
    {
        using var key = Registry.CurrentUser.CreateSubKey(ViewerKey);
        if (pin is null)
        {
            key.DeleteValue(endpoint, throwOnMissingValue: false);
            using var credentials = Registry.CurrentUser.OpenSubKey(DeviceCredentialKey, writable: true);
            credentials?.DeleteValue(endpoint, throwOnMissingValue: false);
        }
        else key.SetValue(endpoint, pin, RegistryValueKind.String);
    }

    public static void ClearServerTrust(string endpoint)
    {
        if (!ConnectionHistory.IsCanonicalEndpoint(endpoint))
            throw new ArgumentException("Invalid connection endpoint", nameof(endpoint));
        IPEndPoint.TryParse(endpoint, out var selectedIp);
        foreach (string path in new[] { ViewerKey, DeviceCredentialKey })
        {
            using var key = Registry.CurrentUser.OpenSubKey(path, writable: true);
            if (key is null) continue;
            foreach (string saved in key.GetValueNames())
            {
                if (saved.Equals(endpoint, StringComparison.OrdinalIgnoreCase) ||
                    selectedIp is not null && IPEndPoint.TryParse(saved, out var savedIp) && savedIp.Address.Equals(selectedIp.Address))
                    key.DeleteValue(saved, throwOnMissingValue: false);
            }
        }
    }

}
