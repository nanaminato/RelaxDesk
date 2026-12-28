using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Mobile;

internal sealed record SavedHostEntry(string Name, string Host, int Port, string Fingerprint, string Username, long LastUsedUtcTicks)
{
    public Guid Id { get; init; }
    public DeviceRelayTarget? Relay { get; init; }
    public DeviceRelayTarget[]? AdditionalDirectoryAliases { get; init; }
    public string? StunHost { get; init; }
    public ConnectionEndpoint[]? AdditionalEndpoints { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("addressFamilyPreference")]
    public AddressFamilyPreference AddressPreference { get; init; }
    public ConnectionPathPreference PathPreference { get; init; }
    public ConnectionEndpoint? RequiredDirectEndpoint { get; init; }
}

internal sealed record SavedHostDocument(int Format, List<SavedHostEntry> Entries)
{
    internal const int CurrentFormat = 3;
    internal const int MaximumEntries = 32;
    const int MaximumCharacters = 512 * 1024;

    internal static SavedHostDocument Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(CurrentFormat, []);
        if (json.Length > MaximumCharacters) throw new InvalidDataException("Saved host list is too large.");
        if (json.AsSpan().TrimStart()[0] == '[')
        {
            var legacy = JsonSerializer.Deserialize(json, SavedHostJson.Default.ListSavedHostEntry) ??
                throw new InvalidDataException("Missing saved host list.");
            var migrated = new SavedHostDocument(2, legacy.Select(entry => entry is null
                ? throw new InvalidDataException("Missing saved host.")
                : entry with { Id = Guid.NewGuid(), AdditionalEndpoints = null, AdditionalDirectoryAliases = null, PathPreference = ConnectionPathPreference.Automatic,
                    RequiredDirectEndpoint = null }).ToList());
            migrated.Validate();
            return migrated;
        }
        var document = JsonSerializer.Deserialize(json, SavedHostJson.Default.SavedHostDocument) ??
            throw new InvalidDataException("Missing saved host document.");
        if (document.Format != CurrentFormat) throw new InvalidDataException("Unsupported saved host format.");
        document.Validate();
        return document;
    }

    internal string Write()
    {
        var document = this with { Format = CurrentFormat };
        document.Validate();
        string json = JsonSerializer.Serialize(document, SavedHostJson.Default.SavedHostDocument);
        if (json.Length > MaximumCharacters) throw new InvalidDataException("Saved host list is too large.");
        return json;
    }

    void Validate()
    {
        if (Entries is null || Entries.Count > MaximumEntries)
            throw new InvalidDataException("Invalid saved host list.");
        var ids = new HashSet<Guid>();
        foreach (var entry in Entries)
        {
            if (entry is null || entry.Id == Guid.Empty || !ids.Add(entry.Id) ||
                entry.Host is null || entry.Fingerprint is null || entry.Username is null || entry.Name is null)
                throw new InvalidDataException("Invalid saved host identity.");
            if (!Enum.IsDefined(entry.PathPreference) ||
                !DirectEndpointList.IsValidSelection(entry.PathPreference, entry.RequiredDirectEndpoint) ||
                entry.PathPreference == ConnectionPathPreference.RelayOnly && entry.Relay is null)
                throw new InvalidDataException("Invalid saved connection path preference.");
            if (entry.AdditionalEndpoints is { } additional &&
                (additional.Length > DirectEndpointList.MaximumAdditional ||
                 additional.Any(endpoint => endpoint is null ||
                     !ConnectionHistory.TryEndpoint(endpoint.Address, endpoint.Port, out var canonical) || endpoint != canonical) ||
                 additional.Distinct().Count() != additional.Length ||
                 entry.Relay is null && ConnectionHistory.TryEndpoint(entry.Host, entry.Port, out var primary) &&
                    additional.Contains(primary)))
                throw new InvalidDataException("Invalid additional host addresses.");
            if (entry.AdditionalDirectoryAliases is { Length: > 0 } aliases &&
                (entry.Relay is not { } relay || !relay.MatchesFingerprint(entry.Fingerprint) ||
                 !DeviceDirectoryProtocol.IsHash(entry.Fingerprint) || aliases.Length > 15 ||
                 aliases.Any(alias => alias?.Directory?.Origin is not { IsAbsoluteUri: true } origin ||
                     DeviceDirectorySettings.Parse(origin.AbsoluteUri, alias.Directory.ServerId.ToString("D")) is null ||
                     !DeviceDirectoryProtocol.IsDeviceId(alias.DeviceId) || !alias.MatchesFingerprint(entry.Fingerprint) ||
                     alias.Directory.CertificateSha256 is { } pin && !DeviceDirectoryProtocol.IsHash(pin)) ||
                 aliases.Append(relay).DistinctBy(alias => (alias.Directory.Origin, alias.Directory.ServerId, alias.DeviceId))
                    .Count() != aliases.Length + 1))
                throw new InvalidDataException("Invalid directory aliases.");
        }
    }
}

[JsonSerializable(typeof(SavedHostDocument))]
[JsonSerializable(typeof(List<SavedHostEntry>))]
internal sealed partial class SavedHostJson : JsonSerializerContext;
