using System.Text.Json;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public sealed record SavedComputer(Guid Id, string Name, ConnectionEndpoint? Endpoint, DeviceRelayTarget? Relay,
    string UserName, ViewerPreferences Preferences, Guid? CredentialId, bool Favorite,
    DateTimeOffset CreatedAt, DateTimeOffset? LastConnectedAt = null, bool Imported = false, int? LegacyHistoryOrder = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Address => Relay?.DeviceId ?? Endpoint?.ToString() ?? "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string TrustKey => Relay is { } route
        ? $"relay:{route.Directory.Origin.AbsoluteUri}:{route.Directory.ServerId:D}:{route.DeviceId}" : Address;

    internal void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 96 || CreatedAt == default ||
            LegacyHistoryOrder is < 0 or >= ConnectionHistory.Capacity ||
            (Endpoint is null) == (Relay is null) || CredentialId == Guid.Empty || Preferences is null ||
            UserName is null || (UserName.Length > 0 && !PasswordVerifier.ValidUserName(UserName)) ||
            (CredentialId is not null && UserName.Length == 0))
            throw new InvalidDataException("Invalid saved computer");
        if (Endpoint is { } direct && ConnectionHistory.Endpoint(direct.Address, direct.Port) != direct)
            throw new InvalidDataException("Invalid saved address");
        if (Relay is { } route && (route.Directory?.Origin is not { IsAbsoluteUri: true } origin ||
            DeviceDirectorySettings.Parse(origin.AbsoluteUri, route.Directory.ServerId.ToString()) is null ||
            !DeviceDirectoryProtocol.IsDeviceId(route.DeviceId) || !DeviceDirectoryProtocol.IsHash(route.HostFingerprint) ||
            (route.Directory.CertificateSha256 is { } pin && !DeviceDirectoryProtocol.IsHash(pin))))
            throw new InvalidDataException("Invalid saved directory route");
        Preferences.Validate();
    }
}

public sealed record SavedComputers(int Format, SavedComputer[] Entries, bool SaveThumbnails = false, bool ListView = false,
    DeviceDirectorySettings[]? DirectoryServers = null);

public sealed class SavedComputerStore(string file)
{
    readonly string path = Path.GetFullPath(file);
    const int MaximumBytes = 4 * 1024 * 1024;
    const int MaximumEntries = 1000;

    void Guard(string candidate)
    {
        for (string? current = candidate; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Device storage path is redirected");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    SavedComputers? Read(string candidate)
    {
        Guard(candidate);
        if (!File.Exists(candidate)) return null;
        using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("Device collection is too large");
        var value = JsonSerializer.Deserialize<SavedComputers>(stream) ?? throw new InvalidDataException("Missing device collection");
        Validate(value);
        return value;
    }

    static bool ValidDirectory(DeviceDirectorySettings? settings) =>
        settings?.Origin is { IsAbsoluteUri: true } origin &&
        DeviceDirectorySettings.Parse(origin.AbsoluteUri, settings.ServerId.ToString()) is not null &&
        (settings.CertificateSha256 is null || DeviceDirectoryProtocol.IsHash(settings.CertificateSha256));

    static void Validate(SavedComputers value)
    {
        if (value.Format != 1) throw new NotSupportedException("Unsupported device collection version");
        if (value.Entries is null || value.Entries.Length > MaximumEntries) throw new InvalidDataException("Invalid device collection");
        if (value.DirectoryServers is { } servers &&
            (servers.Length > 100 || servers.Any(server => !ValidDirectory(server)) ||
             servers.Select(server => (server.Origin, server.ServerId)).Distinct().Count() != servers.Length))
            throw new InvalidDataException("Invalid directory server catalog");
        var ids = new HashSet<Guid>();
        foreach (var device in value.Entries)
        {
            if (device is null || !ids.Add(device.Id)) throw new InvalidDataException("Invalid device identifier");
            device.Validate();
        }
    }

    SavedComputers? ReadCurrent(out bool recovered)
    {
        recovered = false;
        try
        {
            var result = Read(path);
            if (result is not null) return result;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            var backup = Read(path + ".bak");
            if (backup is null) throw;
            recovered = true;
            return backup;
        }
        var fallback = Read(path + ".bak");
        recovered = fallback is not null;
        return fallback;
    }

    public SavedComputers? Load() => ReadCurrent(out _);

    public SavedComputers Update(Func<SavedComputers?, SavedComputers> change, bool replaceBackup = false)
    {
        var directory = Path.GetDirectoryName(path)!;
        Guard(path);
        Directory.CreateDirectory(directory);
        Guard(path);
        Guard(path + ".lock");
        using var locked = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var result = change(ReadCurrent(out bool recovered));
        Validate(result);
        string temporary = Path.Combine(directory, $"devices-{Guid.NewGuid():N}.tmp");
        string backup = path + ".bak";
        string backupTemporary = temporary + ".bak";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
            if (bytes.Length > MaximumBytes) throw new InvalidDataException("Device collection is too large");
            WriteTemporary(temporary, bytes);
            Guard(path);
            Guard(backup);
            if (replaceBackup)
            {
                // A deletion must also disappear from the recovery copy.
                WriteTemporary(backupTemporary, bytes);
                File.Move(backupTemporary, backup, overwrite: true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, replaceBackup || recovered ? null : backup);
            else File.Move(temporary, path);
            return result;
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(backupTemporary);
        }
    }

    static void WriteTemporary(string candidate, byte[] bytes)
    {
        using var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(flushToDisk: true);
    }
}
