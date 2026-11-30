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
            return key?.GetValue(valueName) is string[] { Length: 2 } values
                ? DeviceDirectorySettings.Parse(values[0], values[1]) : null;
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException)
        { return null; }
    }

    public void Write(DeviceDirectorySettings? settings)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        if (settings is null) key.DeleteValue(valueName, throwOnMissingValue: false);
        else key.SetValue(valueName, new[] { settings.Origin.AbsoluteUri, settings.ServerId.ToString("D") }, RegistryValueKind.MultiString);
    }
}
