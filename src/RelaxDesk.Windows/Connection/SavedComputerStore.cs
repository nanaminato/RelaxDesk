using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Windows.Connection;

public sealed record SavedComputer(Guid Id, string Name, ConnectionEndpoint? Endpoint, DeviceRelayTarget? Relay,
    string UserName, ViewerPreferences Preferences, Guid? CredentialId, bool Favorite,
    DateTimeOffset CreatedAt, DateTimeOffset? LastConnectedAt = null, bool Imported = false, int? LegacyHistoryOrder = null)
{
    public ConnectionEndpoint[]? AdditionalEndpoints { get; init; }
    public DeviceRelayTarget[]? AdditionalDirectoryAliases { get; init; }
    public string? VerifiedHostFingerprint { get; init; }
    public string? PreferredDisplay { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("addressFamilyPreference")]
    public AddressFamilyPreference AddressPreference { get; init; }
    public ConnectionPathPreference PathPreference { get; init; }
    public ConnectionEndpoint? RequiredDirectEndpoint { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Address => Relay is { } relay
        ? Endpoint is { } direct ? $"{relay.DeviceId} · {direct}" : relay.DeviceId
        : Endpoint?.ToString() ?? "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string TrustKey => Relay is { } route
        ? $"relay:{route.Directory.Origin.AbsoluteUri}:{route.Directory.ServerId:D}:{route.DeviceId}" : Address;

    internal void Validate(int format)
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 96 || CreatedAt == default ||
            LegacyHistoryOrder is < 0 or >= ConnectionHistory.Capacity ||
            Endpoint is null && Relay is null || CredentialId == Guid.Empty || Preferences is null ||
            UserName is null || (UserName.Length > 0 && !PasswordVerifier.ValidUserName(UserName)) ||
            (CredentialId is not null && UserName.Length == 0))
            throw new InvalidDataException("Invalid saved computer");
        if (Endpoint is { } direct && ConnectionHistory.Endpoint(direct.Address, direct.Port) != direct)
            throw new InvalidDataException("Invalid saved address");
        if (Relay is { } route && !ValidAlias(route))
            throw new InvalidDataException("Invalid saved directory route");
        if (!Enum.IsDefined(PathPreference) || !DirectEndpointList.IsValidSelection(PathPreference, RequiredDirectEndpoint) ||
            PathPreference == ConnectionPathPreference.RelayOnly && Relay is null ||
            format == 1 && PathPreference != ConnectionPathPreference.Automatic)
            throw new InvalidDataException("Invalid saved connection path preference");
        if (format == 1 && (AdditionalEndpoints is not null || AdditionalDirectoryAliases is not null || VerifiedHostFingerprint is not null) ||
            VerifiedHostFingerprint is { } fingerprint && (!DeviceDirectoryProtocol.IsHash(fingerprint) ||
                Relay is { } primary && !primary.MatchesFingerprint(fingerprint)))
            throw new InvalidDataException("Invalid saved Host identity");
        if (PreferredDisplay is { } display && display != "all" && !DeviceDirectoryProtocol.IsHash(display))
            throw new InvalidDataException("Invalid saved display identity");
        if (AdditionalEndpoints is { } endpoints &&
            (endpoints.Length > 15 || endpoints.Any(item => item is null || item == Endpoint ||
                ConnectionHistory.Endpoint(item.Address, item.Port) != item) ||
             endpoints.Select(item => item.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != endpoints.Length))
            throw new InvalidDataException("Invalid additional addresses");
        if (AdditionalDirectoryAliases is { } aliases &&
            (aliases.Length > 15 || aliases.Any(item => !ValidAlias(item) || VerifiedHostFingerprint is null ||
                !item.MatchesFingerprint(VerifiedHostFingerprint)) ||
             aliases.Concat(Relay is { } alias ? [alias] : []).Select(item =>
                 (item.Directory.Origin, item.Directory.ServerId, item.DeviceId)).Distinct().Count() !=
                 aliases.Length + (Relay is null ? 0 : 1)))
            throw new InvalidDataException("Invalid additional directory aliases");
        Preferences.Validate();
    }

    private static bool ValidAlias(DeviceRelayTarget? route) =>
        route?.Directory?.Origin is { IsAbsoluteUri: true } origin &&
        DeviceDirectorySettings.Parse(origin.AbsoluteUri, route.Directory.ServerId.ToString()) is not null &&
        DeviceDirectoryProtocol.IsDeviceId(route.DeviceId) && DeviceDirectoryProtocol.IsHash(route.HostFingerprint) &&
        (route.Directory.CertificateSha256 is not { } pin || DeviceDirectoryProtocol.IsHash(pin));
}

public sealed record SavedComputers(int Format, SavedComputer[] Entries, bool SaveThumbnails = false, bool ListView = false,
    DeviceDirectorySettings[]? DirectoryServers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ThumbnailSourceMode? ThumbnailMode = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ClipboardFileLimit { get; init; }

    [JsonIgnore]
    public ThumbnailSourceMode EffectiveThumbnailMode =>
        ThumbnailMode is { } mode && Enum.IsDefined(mode)
            ? mode
            : (SaveThumbnails ? ThumbnailSourceMode.Automatic : ThumbnailSourceMode.Off);
}

public sealed class SavedComputerStore(string file)
{
    public const int CurrentFormat = 2;
    private readonly string _path = Path.GetFullPath(file);
    private const int MaximumBytes = 4 * 1024 * 1024;
    private const int MaximumEntries = 1000;

    internal static void Guard(string candidate)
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

    private SavedComputers? Read(string candidate)
    {
        Guard(candidate);
        if (!File.Exists(candidate)) return null;
        using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("Device collection is too large");
        var value = JsonSerializer.Deserialize<SavedComputers>(stream) ?? throw new InvalidDataException("Missing device collection");
        Validate(value);
        return value;
    }

    private static bool ValidDirectory(DeviceDirectorySettings? settings) =>
        settings?.Origin is { IsAbsoluteUri: true } origin &&
        DeviceDirectorySettings.Parse(origin.AbsoluteUri, settings.ServerId.ToString()) is not null &&
        (settings.CertificateSha256 is null || DeviceDirectoryProtocol.IsHash(settings.CertificateSha256));

    private static void Validate(SavedComputers value)
    {
        if (value.Format is not (1 or CurrentFormat)) throw new NotSupportedException("Unsupported device collection version");
        if (value.Entries is null || value.Entries.Length > MaximumEntries) throw new InvalidDataException("Invalid device collection");
        if (value.DirectoryServers is { } servers &&
            (servers.Length > 100 || servers.Any(server => !ValidDirectory(server)) ||
             servers.Select(server => (server.Origin, server.ServerId)).Distinct().Count() != servers.Length))
            throw new InvalidDataException("Invalid directory server catalog");
        var ids = new HashSet<Guid>();
        foreach (var device in value.Entries)
        {
            if (device is null || !ids.Add(device.Id)) throw new InvalidDataException("Invalid device identifier");
            device.Validate(value.Format);
        }
    }

    private SavedComputers? ReadCurrent(out bool recovered)
    {
        recovered = false;
        try
        {
            var result = Read(_path);
            if (result is not null) return result;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            var backup = Read(_path + ".bak");
            if (backup is null) throw;
            recovered = true;
            return backup;
        }
        var fallback = Read(_path + ".bak");
        recovered = fallback is not null;
        return fallback;
    }

    // Reading another viewer's settings must never trigger migration or backup writes.
    internal SavedComputers? ReadOnlySnapshot() => Read(_path);

    public SavedComputers? Load()
    {
        var result = ReadCurrent(out _);
        if (result is not { Format: 1 }) return result;
        using var locked = AcquireWriteLock();
        result = ReadCurrent(out bool recovered);
        return result is { Format: 1 }
            ? Write(result with { Format = CurrentFormat }, recovered, replaceBackup: false, preserveBackup: true)
            : result;
    }

    public SavedComputers Update(Func<SavedComputers?, SavedComputers> change, bool replaceBackup = false)
    {
        using var locked = AcquireWriteLock();
        var current = ReadCurrent(out bool recovered);
        var result = change(current is { Format: 1 } ? current with { Format = CurrentFormat } : current);
        if (result.Format == 1) result = result with { Format = CurrentFormat };
        return Write(result, recovered, replaceBackup, preserveBackup: current is { Format: 1 });
    }

    internal FileStream AcquireWriteLock()
    {
        var directory = Path.GetDirectoryName(_path)!;
        Guard(_path);
        Directory.CreateDirectory(directory);
        Guard(_path);
        Guard(_path + ".lock");
        return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private SavedComputers Write(SavedComputers result, bool recovered, bool replaceBackup, bool preserveBackup = false)
    {
        Validate(result);
        string directory = Path.GetDirectoryName(_path)!;
        string temporary = Path.Combine(directory, $"devices-{Guid.NewGuid():N}.tmp");
        string backup = _path + ".bak";
        string backupTemporary = temporary + ".bak";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
            if (bytes.Length > MaximumBytes) throw new InvalidDataException("Device collection is too large");
            WriteTemporary(temporary, bytes);
            Guard(_path);
            Guard(backup);
            if (replaceBackup)
            {
                // A deletion must also disappear from the recovery copy.
                WriteTemporary(backupTemporary, bytes);
                File.Move(backupTemporary, backup, overwrite: true);
            }
            if (File.Exists(_path))
                File.Replace(temporary, _path, replaceBackup || recovered || preserveBackup && File.Exists(backup) ? null : backup);
            else File.Move(temporary, _path);
            return result;
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(backupTemporary);
        }
    }

    private static void WriteTemporary(string candidate, byte[] bytes)
    {
        using var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        output.Flush(flushToDisk: true);
    }
}
