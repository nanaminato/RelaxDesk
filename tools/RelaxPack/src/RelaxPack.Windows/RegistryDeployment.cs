using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public interface IUserRegistry
{
    object? Read(string key, string name);
    void CheckWriteAccess(string key);
    void Write(string key, string name, string value);
    void Delete(string key, string name);
    void NotifyEnvironmentChanged() { }
}

[SupportedOSPlatform("windows")]
internal sealed partial class CurrentUserRegistry : IUserRegistry
{
    public void CheckWriteAccess(string key)
    {
        string candidate = key.Replace('/', '\\');
        while (candidate.Length != 0)
        {
            using var parent = Registry.CurrentUser.OpenSubKey(candidate, writable: true);
            if (parent is not null)
                return;
            int separator = candidate.LastIndexOf('\\');
            candidate = separator < 0 ? "" : candidate[..separator];
        }
        using var root = Registry.CurrentUser.OpenSubKey("", writable: true);
        if (root is null)
            throw new IOException("The per-user registry root is unavailable.");
    }

    public object? Read(string key, string name)
    {
        using var parent = Registry.CurrentUser.OpenSubKey(key.Replace('/', '\\'));
        object? value = parent?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value is null || parent!.GetValueKind(name) == RegistryValueKind.String ? value : RegistryValueKind.Unknown;
    }

    public void Write(string key, string name, string value)
    {
        using var parent = Registry.CurrentUser.CreateSubKey(key.Replace('/', '\\'));
        parent.SetValue(name, value, RegistryValueKind.String);
        parent.Flush();
    }

    public void Delete(string key, string name)
    {
        using var parent = Registry.CurrentUser.OpenSubKey(key.Replace('/', '\\'), writable: true);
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

internal sealed class RegistryDeployment(IUserRegistry registry)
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
        var previous = (before ?? []).ToDictionary(Identity);
        var desired = (after ?? []).ToDictionary(Identity);
        var changes = new List<(RegistryString Address, string? Replacement)>();
        foreach (var key in previous.Keys.Union(desired.Keys))
        {
            previous.TryGetValue(key, out var old);
            desired.TryGetValue(key, out var updated);
            var address = (updated ?? old)!;
            object? current = registry.Read(address.Key, address.Name);
            if (current is not null)
            {
                if (!verifyOnly && updated is not null && Equals(current, updated.Value))
                    continue;
                if (old is null || !Equals(current, old.Value))
                    throw new IOException($"Registry value is unowned or was modified: HKCU/{address.Key} ({address.Name}).");
            }
            if (current is not null || updated is not null)
            {
                if (verifyOnly)
                    registry.CheckWriteAccess(address.Key);
                changes.Add((address, updated?.Value));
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
