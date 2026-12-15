using Microsoft.Win32;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Windows.Connection;

public sealed class DirectoryPreferences(bool host)
{
    private const string KeyPath = @"Software\RelaxDesk\DeviceDirectory";
    private readonly string _valueName = host ? "Host" : "Viewer";

    public static string ReadAdmin(DeviceDirectorySettings? settings)
    {
        if (settings is null) return "";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue("Admin." + ViewerAccess.KeyName(settings)) as string ?? "";
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        { return ""; }
    }

    public static void RememberAdmin(DeviceDirectorySettings settings, Uri page)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue("Admin." + ViewerAccess.KeyName(settings), page.GetLeftPart(UriPartial.Authority));
    }

    public DeviceDirectorySettings? Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key?.GetValue(_valueName) is not string[] { Length: 2 or 3 or 4 } values ||
                DeviceDirectorySettings.Parse(values[0], values[1]) is not { } settings) return null;
            switch (values.Length)
            {
                case 2:
                    return settings;
                case 4 when values[3] != "direct":
                    return null;
            }

            string? pin = values.Length == 4 && values[2] == "-" ? null : values[2];
            if (pin is not null && (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit))) return null;
            return settings with { CertificateSha256 = pin?.ToUpperInvariant(), UseSystemProxy = values.Length != 4 };
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        { return null; }
    }

    public void Write(DeviceDirectorySettings? settings)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        if (settings is null) key.DeleteValue(_valueName, throwOnMissingValue: false);
        else
        {
            string origin = settings.Origin.AbsoluteUri, serverId = settings.ServerId.ToString("D");
            string[] values = !settings.UseSystemProxy
                ? [origin, serverId, settings.CertificateSha256 ?? "-", "direct"]
                : settings.CertificateSha256 is { } pin ? [origin, serverId, pin] : [origin, serverId];
            key.SetValue(_valueName, values, RegistryValueKind.MultiString);
        }
    }
}
