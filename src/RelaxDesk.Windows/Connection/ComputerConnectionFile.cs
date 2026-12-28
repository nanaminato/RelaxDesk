using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Windows.Connection;

public sealed record ConnectionFileDirectory(string Origin, Guid ServerId, string DeviceId)
{
    internal static ConnectionFileDirectory From(DeviceRelayTarget target) =>
        new(target.Directory.Origin.AbsoluteUri, target.Directory.ServerId, target.DeviceId);

    internal DeviceDirectorySettings Validate()
    {
        if (Origin is null || !DeviceDirectoryProtocol.IsDeviceId(DeviceId) ||
            DeviceDirectorySettings.Parse(Origin, ServerId.ToString()) is not { } settings ||
            settings.Origin.AbsoluteUri != Origin)
            throw new InvalidDataException("Invalid connection file directory");
        return settings;
    }
}

public sealed record ComputerConnectionFile(
    int Version, string Name, ConnectionEndpoint? Endpoint, ConnectionFileDirectory? Directory,
    string UserName, string? HostFingerprint, ViewerPreferences Preferences,
    ConnectionEndpoint[]? AdditionalEndpoints, ConnectionFileDirectory[]? AdditionalDirectories,
    ConnectionPathPreference PathPreference, ConnectionEndpoint? RequiredDirectEndpoint,
    [property: JsonPropertyName("addressFamilyPreference")] AddressFamilyPreference AddressPreference = default)
{
    public const int CurrentVersion = 1;
    public const int MaximumBytes = 32 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = true,
        MaxDepth = 12
    };

    public static ComputerConnectionFile From(SavedComputer device, string? localPin)
    {
        device.Validate(SavedComputerStore.CurrentFormat);
        return new(CurrentVersion, device.Name, device.Endpoint,
            device.Relay is { } relay ? ConnectionFileDirectory.From(relay) : null,
            device.UserName, device.VerifiedHostFingerprint ?? device.Relay?.HostFingerprint ?? localPin,
            device.Preferences with { LoginNames = [], MicrophoneDeviceId = null },
            device.AdditionalEndpoints, device.AdditionalDirectoryAliases?.Select(ConnectionFileDirectory.From).ToArray(),
            device.PathPreference, device.RequiredDirectEndpoint, device.AddressPreference);
    }

    public byte[] Encode()
    {
        Validate();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
        if (json.Length > MaximumBytes) throw new InvalidDataException("Connection file is too large");
        return json;
    }

    public static ComputerConnectionFile Decode(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaximumBytes) throw new InvalidDataException("Connection file is too large");
        var file = JsonSerializer.Deserialize<ComputerConnectionFile>(json, JsonOptions)
            ?? throw new InvalidDataException("Missing connection file data");
        file.Validate();
        return file;
    }

    // The caller supplies a fingerprint obtained independently of the file.
    // Relay TLS policy comes from this machine's configuration.
    public SavedComputer CreateComputer(string confirmedFingerprint, IReadOnlyList<DeviceDirectorySettings> directories)
    {
        Validate();
        if (!DeviceDirectoryProtocol.IsHash(confirmedFingerprint) ||
            HostFingerprint is { } expected && expected != confirmedFingerprint)
            throw new InvalidDataException("Connection file Host fingerprint could not be confirmed");
        return Build(confirmedFingerprint, directories);
    }

    private void Validate()
    {
        if (Version != CurrentVersion || Name is null || Name.Any(char.IsControl) ||
            Preferences is null || Preferences.MicrophoneDeviceId is not null || Preferences.LoginNames is not { Length: 0 } ||
            HostFingerprint is { } hash && !DeviceDirectoryProtocol.IsHash(hash) ||
            (Directory is not null || AdditionalDirectories is not null) && HostFingerprint is null ||
            Endpoint is null && Directory is null || AdditionalDirectories is { Length: > 15 })
            throw new InvalidDataException("Invalid connection file");
        Build(HostFingerprint, []);
    }

    private SavedComputer Build(string? fingerprint, IReadOnlyList<DeviceDirectorySettings> directories)
    {
        DeviceRelayTarget Route(ConnectionFileDirectory item)
        {
            var route = item.Validate();
            var configured = directories.FirstOrDefault(server => server.Origin == route.Origin && server.ServerId == route.ServerId);
            return new(configured ?? route, item.DeviceId, fingerprint!);
        }
        var device = new SavedComputer(Guid.NewGuid(), Name, Endpoint, Directory is { } relay ? Route(relay) : null,
            UserName, Preferences, null, false, DateTimeOffset.UtcNow)
        {
            AdditionalEndpoints = AdditionalEndpoints,
            AdditionalDirectoryAliases = AdditionalDirectories?.Select(item =>
                Route(item ?? throw new InvalidDataException("Invalid connection file directory"))).ToArray(),
            VerifiedHostFingerprint = fingerprint,
            PathPreference = PathPreference,
            AddressPreference = AddressPreference,
            RequiredDirectEndpoint = RequiredDirectEndpoint
        };
        device.Validate(SavedComputerStore.CurrentFormat);
        return device;
    }
}
