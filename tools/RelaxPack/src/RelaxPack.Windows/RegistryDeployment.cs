using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public interface IUserRegistry
{
    object? Read(string key, string name);
    void CheckWriteAccess(string key);
    void Write(string key, string name, object value);
    void Delete(string key, string name);
    void NotifyEnvironmentChanged() { }
}

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsRegistry(bool machine) : IUserRegistry
{
    private RegistryKey Root => machine ? Registry.LocalMachine : Registry.CurrentUser;
    public void CheckWriteAccess(string key)
    {
        string candidate = key.Replace('/', '\\');
        while (candidate.Length != 0)
        {
            using var parent = Root.OpenSubKey(candidate, writable: true);
            if (parent is not null)
                return;
            int separator = candidate.LastIndexOf('\\');
            candidate = separator < 0 ? "" : candidate[..separator];
        }
        using var root = Root.OpenSubKey("", writable: true);
        if (root is null)
            throw new IOException("The per-user registry root is unavailable.");
    }

    public object? Read(string key, string name)
    {
        using var parent = Root.OpenSubKey(key.Replace('/', '\\'));
        object? value = parent?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null)
            return null;
        return parent!.GetValueKind(name) switch
        {
            RegistryValueKind.String or RegistryValueKind.DWord or RegistryValueKind.QWord => value,
            RegistryValueKind.ExpandString when value is string text => new RegistryString.ExpandableValue(text),
            _ => RegistryValueKind.Unknown
        };
    }

    public void Write(string key, string name, object value)
    {
        using var parent = Root.CreateSubKey(key.Replace('/', '\\'));
        if (value is RegistryString.ExpandableValue expandable)
            parent.SetValue(name, expandable.Text, RegistryValueKind.ExpandString);
        else
            parent.SetValue(name, value, value switch
            {
                int => RegistryValueKind.DWord,
                long => RegistryValueKind.QWord,
                _ => RegistryValueKind.String
            });
        parent.Flush();
    }

    public void Delete(string key, string name)
    {
        using var parent = Root.OpenSubKey(key.Replace('/', '\\'), writable: true);
        parent?.DeleteValue(name, throwOnMissingValue: false);
        parent?.Flush();
    }

    public void NotifyEnvironmentChanged()
    {
        // Shell processes refresh their user environment on WM_SETTINGCHANGE.
        // Notification is best effort and does not control the committed registry state.
        SendMessageTimeout(0xffff, 0x001a, 0, "Environment", 2, 100, out _);
    }

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SendMessageTimeout(nint window, uint message, nuint wParam, string change,
        uint flags, uint timeout, out nuint result);
}

internal sealed class RegistryDeployment(IUserRegistry registry, string? machineProductId = null)
{
    public static RegistryString[]? Resolve(RegistryString[]? entries, UserEnvironmentVariable[]? environment, string root)
    {
        if (entries is null && environment is null)
            return null;
        var resolved = (entries ?? []).Concat((environment ?? [])
            .Select(entry => new RegistryString("Environment", entry.Name, entry.Value))).Select(entry => entry with
        {
            Value = entry.Value.Replace("{installDir}", root, StringComparison.Ordinal)
        }).ToArray();
        RegistryString.Validate(resolved, allowEnvironment: true);
        return resolved;
    }

    public void Update(RegistryString[]? before, RegistryString[]? after, bool verifyOnly = false)
    {
        RegistryString.Validate(before, allowEnvironment: true);
        RegistryString.Validate(after, allowEnvironment: true);
        if (machineProductId is not null && (before ?? []).Concat(after ?? []).Any(entry =>
            !entry.Key.Equals(InstalledAppRegistration.Key(machineProductId), StringComparison.OrdinalIgnoreCase)
            || entry.ExpandString || entry.Qword || entry.Dword != (entry.Name == "EstimatedSize")
            || entry.Name is not ("DisplayName" or "DisplayVersion" or "Publisher" or "InstallLocation"
                or "UninstallString" or "QuietUninstallString" or "DisplayIcon" or "EstimatedSize")))
            throw new InvalidDataException("Machine registry operations are limited to this product's Installed Apps entry.");
        var previous = (before ?? []).ToDictionary(Identity);
        var desired = (after ?? []).ToDictionary(Identity);
        var changes = new List<(RegistryString Address, object? Replacement)>();
        foreach (var key in previous.Keys.Union(desired.Keys))
        {
            previous.TryGetValue(key, out var old);
            desired.TryGetValue(key, out var updated);
            var address = (updated ?? old)!;
            object? current = registry.Read(address.Key, address.Name);
            object? previousValue = old?.ToNativeValue();
            object? replacement = updated?.ToNativeValue();
            if (current is not null)
            {
                if (!verifyOnly && updated is not null && Equals(current, replacement))
                    continue;
                if (old is null || !Equals(current, previousValue))
                    throw new RegistryValueConflictException(machineProductId is null ? "HKCU" : "HKLM", address.Key, address.Name);
            }
            if (current is not null || updated is not null)
            {
                if (verifyOnly)
                    registry.CheckWriteAccess(address.Key);
                changes.Add((address, replacement));
            }
        }
        if (verifyOnly)
            return;
        foreach (var change in changes)
        {
            if (change.Replacement is null)
                registry.Delete(change.Address.Key, change.Address.Name);
            else
                registry.Write(change.Address.Key, change.Address.Name, change.Replacement);
        }
        if (previous.Keys.Concat(desired.Keys).Any(key => key.Item1 == "ENVIRONMENT"))
            registry.NotifyEnvironmentChanged();
    }

    private static (string, string) Identity(RegistryString entry) =>
        (entry.Key.ToUpperInvariant(), entry.Name.ToUpperInvariant());
}
