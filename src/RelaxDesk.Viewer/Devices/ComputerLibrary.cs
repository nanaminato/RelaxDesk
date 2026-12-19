using System.IO;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

internal sealed class ComputerLibrary(string directory)
{
    private readonly SavedComputerStore _store = new(Path.Combine(directory, "devices.json"));
    private readonly ViewerCredentialStore _credentials = new("RelaxDesk.Viewer.Device");
    private readonly ViewerCredentialStore _legacyCredentials = new();

    public ViewerCredential? ReadCredential(SavedComputer device) => device.CredentialId is { } id &&
        _credentials.Read(id.ToString("N")) is { } value && value.UserName == device.UserName ? value : null;

    public async Task<SavedComputers> Load(DeviceDirectorySettings? legacy = null)
    {
        var existing = await Task.Run(_store.Load);
        if (existing is null)
        {
            ConnectionEndpoint[] history;
            try { history = await new ConnectionHistoryStore(Path.Combine(directory, "connections.json")).Load(); }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException)
            {
                ViewerSessionLog.Record("device-history-import-invalid", error);
                history = [];
            }
            existing = await Task.Run(() => _store.Update(current => current ?? Import(history)));
        }
        return await NormalizeDirectories(existing, legacy);
    }

    private async Task<SavedComputers> NormalizeDirectories(SavedComputers existing, DeviceDirectorySettings? legacy)
    {
        if (existing.DirectoryServers is { } current && current.SequenceEqual(MergeDirectories(existing, legacy)))
            return existing;
        return await Change(candidate => candidate with { DirectoryServers = MergeDirectories(candidate, legacy) });
    }

    private static DeviceDirectorySettings[] MergeDirectories(SavedComputers collection,
        DeviceDirectorySettings? legacy = null) =>
        DeviceDirectoryCatalog.Merge((collection.DirectoryServers ?? []).Cast<DeviceDirectorySettings?>()
            .Concat(collection.Entries.SelectMany(entry =>
                (entry.Relay is { } relay ? new[] { relay.Directory } : []).Concat(
                    entry.AdditionalDirectoryAliases?.Select(alias => alias.Directory) ?? [])))
            .Concat(legacy is null ? [] : [legacy]))
            .Take(100).ToArray();

    public ViewerPreferences DefaultPreferences()
    {
        try { return new ViewerPreferencesStore(Path.Combine(directory, "viewer.json")).Load(); }
        catch (Exception error) when (StorageError(error)) { return ViewerPreferences.OfficeDefaults; }
    }

    public Task<SavedComputers> SaveClipboardFileLimit(int limit)
    {
        int normalized = RelaxDesk.Core.Clipboard.ClipboardFiles.NormalizeMaximumEntries(limit);
        var store = new ViewerPreferencesStore(Path.Combine(directory, "viewer.json"));
        var updatedDefaults = DefaultPreferences() with { ClipboardFileLimit = normalized };
        store.Save(updatedDefaults);
        return Change(current => current with
        {
            Entries = current.Entries.Select(entry => entry with
            {
                Preferences = entry.Preferences with { ClipboardFileLimit = normalized }
            }).ToArray()
        });
    }

    private SavedComputers Import(ConnectionEndpoint[] history)
    {
        var defaults = DefaultPreferences();
        var now = DateTimeOffset.UtcNow;
        var entries = history.Select((endpoint, index) =>
        {
            string name = defaults.LoginNames.FirstOrDefault(entry => entry.Endpoint == endpoint.ToString())?.UserName ?? "";
            return new SavedComputer(Guid.NewGuid(), endpoint.ToString(), endpoint, null, name,
                defaults with { LoginNames = [] }, null, false, now, Imported: true, LegacyHistoryOrder: index);
        }).ToArray();
        // Migration leaves the existing endpoint-scoped credential intact. Its use is restricted
        // to imported entries, and an explicit edit switches the record to its own credential.
        return new(SavedComputerStore.CurrentFormat, entries);
    }

    public ViewerCredential? ReadLegacyCredential(SavedComputer device) => device.Imported && device.Endpoint is { } endpoint
        && _legacyCredentials.Read(endpoint.ToString()) is { } value &&
        (device.UserName.Length == 0 || device.UserName == value.UserName) ? value : null;

    public Task<SavedComputers> Save(SavedComputer device, string password, bool remember, SavedComputer? expected = null) => Task.Run(() =>
    {
        Guid? previous = null;
        ConnectionEndpoint? previousLegacy = null;
        Guid? next = remember && password.Length > 0 ? Guid.NewGuid() : null;
        SavedComputers result;
        try
        {
            result = _store.Update(current =>
            {
                var collection = current ?? throw new InvalidDataException("Device collection unavailable");
                var old = collection.Entries.FirstOrDefault(entry => entry.Id == device.Id);
                if (expected is not null)
                {
                    if (old is null || old.TrustKey != expected.TrustKey ||
                        old.UserName != expected.UserName || old.CredentialId != expected.CredentialId)
                        return collection;
                    device = old with { UserName = device.UserName };
                }
                previous = old?.CredentialId;
                if (old?.Imported == true) previousLegacy = old.Endpoint;
                if (next is { } id) _credentials.Save(id.ToString("N"), device.UserName, password);
                var saved = device with { CredentialId = next, Imported = false, LastConnectedAt = old?.LastConnectedAt ?? device.LastConnectedAt,
                    LegacyHistoryOrder = old?.LegacyHistoryOrder };
                return collection with { Entries = [.. collection.Entries.Where(entry => entry.Id != device.Id), saved] };
            });
        }
        catch
        {
            RemoveCredential(next);
            throw;
        }
        RemoveCredential(previous);
        RemoveLegacyCredential(previousLegacy);
        return result;
    });

    public Task<SavedComputers> Change(Func<SavedComputers, SavedComputers> change, bool replaceBackup = false) =>
        Task.Run(() => _store.Update(current => change(current ?? throw new InvalidDataException("Device collection unavailable")), replaceBackup));

    public static DeviceDirectorySettings[] DirectoryChoices(SavedComputers collection, DeviceDirectorySettings? legacy = null) =>
        MergeDirectories(collection, legacy);

    public static bool DirectoryInUse(SavedComputers collection, DeviceDirectorySettings server) =>
        collection.Entries.Any(entry =>
            entry.Relay is { } relay && DeviceDirectoryCatalog.Same(relay.Directory, server) ||
            entry.AdditionalDirectoryAliases?.Any(alias => DeviceDirectoryCatalog.Same(alias.Directory, server)) == true);

    public Task<SavedComputers> RememberDirectory(DeviceDirectorySettings server) => Change(current =>
    {
        if (!DeviceDirectoryCatalog.IsValid(server)) throw new InvalidDataException("Invalid directory server");
        var previous = MergeDirectories(current).FirstOrDefault(item => DeviceDirectoryCatalog.Same(item, server));
        if (previous?.CertificateSha256 is not null && server.CertificateSha256 is null)
            server = server with { CertificateSha256 = previous.CertificateSha256 };
        DeviceRelayTarget UpdateProxy(DeviceRelayTarget alias) =>
            alias.Directory.Origin == server.Origin && alias.Directory.ServerId == server.ServerId
                ? alias with
                {
                    Directory = alias.Directory with
                    {
                        UseSystemProxy = server.UseSystemProxy,
                        DisplayName = server.DisplayName,
                        CertificateSha256 = server.CertificateSha256 ?? alias.Directory.CertificateSha256
                    }
                }
                : alias;
        return current with
        {
            Entries = current.Entries.Select(entry => entry with
            {
                Relay = entry.Relay is { } relay ? UpdateProxy(relay) : null,
                AdditionalDirectoryAliases = entry.AdditionalDirectoryAliases?.Select(UpdateProxy).ToArray()
            }).ToArray(),
            DirectoryServers = DeviceDirectoryCatalog.Merge(new DeviceDirectorySettings?[] { server }
                .Concat(MergeDirectories(current))).Take(100).ToArray()
        };
    });

    public Task<SavedComputers> ForgetDirectory(DeviceDirectorySettings server) => Change(current =>
    {
        if (DirectoryInUse(current, server)) throw new InvalidDataException("Directory server is still used");
        return current with
        {
            DirectoryServers = (current.DirectoryServers ?? [])
                .Where(item => !DeviceDirectoryCatalog.Same(item, server)).ToArray()
        };
    });

    public async Task<SavedComputers> Delete(Guid id)
    {
        Guid? credential = null;
        ConnectionEndpoint? legacy = null;
        var result = await Change(current =>
        {
            var device = current.Entries.FirstOrDefault(entry => entry.Id == id);
            credential = device?.CredentialId;
            if (device?.Imported == true) legacy = device.Endpoint;
            return current with { Entries = [.. current.Entries.Where(entry => entry.Id != id)] };
        }, replaceBackup: true);
        RemoveCredential(credential);
        RemoveLegacyCredential(legacy);
        return result;
    }

    private void RemoveLegacyCredential(ConnectionEndpoint? endpoint)
    {
        try { if (endpoint is not null) _legacyCredentials.Delete(endpoint.ToString()); }
        catch (Exception error) when (StorageError(error)) { ViewerSessionLog.Record("legacy-device-credential-cleanup", error); }
    }

    private void RemoveCredential(Guid? key)
    {
        try { if (key is { } id) _credentials.Delete(id.ToString("N")); }
        catch (Exception error) when (StorageError(error)) { ViewerSessionLog.Record("device-credential-cleanup", error); }
    }

    internal static bool StorageError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        System.Security.SecurityException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or NotSupportedException;
}
