using Microsoft.Win32;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public sealed class DirectoryPreferences(bool host)
{
    const string KeyPath = @"Software\RelaxDesk\DeviceDirectory";
    readonly string valueName = host ? "Host" : "Viewer";

    public DeviceDirectorySettings? Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key?.GetValue(valueName) is not string[] { Length: 2 or 3 } values ||
                DeviceDirectorySettings.Parse(values[0], values[1]) is not { } settings) return null;
            if (values.Length == 2) return settings;
            return values[2].Length == 64 && values[2].All(char.IsAsciiHexDigit)
                ? settings with { CertificateSha256 = values[2].ToUpperInvariant() } : null;
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        { return null; }
    }

    public void Write(DeviceDirectorySettings? settings)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        if (settings is null) key.DeleteValue(valueName, throwOnMissingValue: false);
        else key.SetValue(valueName, settings.CertificateSha256 is { } pin
            ? new[] { settings.Origin.AbsoluteUri, settings.ServerId.ToString("D"), pin }
            : new[] { settings.Origin.AbsoluteUri, settings.ServerId.ToString("D") }, RegistryValueKind.MultiString);
    }
}
