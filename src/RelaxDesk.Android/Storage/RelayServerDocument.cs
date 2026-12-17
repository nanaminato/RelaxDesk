using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Mobile;

/// <summary>The explicit, versioned list of Relay servers known to this Viewer.</summary>
internal sealed record RelayServerDocument(int Format, List<DeviceDirectorySettings> Servers)
{
    internal const int CurrentFormat = 1;
    internal const int MaximumServers = 100;
    const int MaximumCharacters = 256 * 1024;

    internal static RelayServerDocument Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(CurrentFormat, []);
        if (json.Length > MaximumCharacters) throw new InvalidDataException("Relay server list is too large.");
        var document = JsonSerializer.Deserialize(json, RelayServerJson.Default.RelayServerDocument) ??
            throw new InvalidDataException("Missing Relay server list.");
        if (document.Format != CurrentFormat) throw new InvalidDataException("Unsupported Relay server format.");
        document.Validate();
        return document;
    }

    internal string Write()
    {
        var document = this with { Format = CurrentFormat };
        document.Validate();
        string json = JsonSerializer.Serialize(document, RelayServerJson.Default.RelayServerDocument);
        if (json.Length > MaximumCharacters) throw new InvalidDataException("Relay server list is too large.");
        return json;
    }

    internal static RelayServerDocument Merge(RelayServerDocument current,
        IEnumerable<DeviceDirectorySettings?> extra) =>
        new(CurrentFormat, DeviceDirectoryCatalog.Merge(current.Servers.Cast<DeviceDirectorySettings?>().Concat(extra))
            .Take(MaximumServers).ToList());

    internal RelayServerDocument ApplyVerifiedSettings(DeviceDirectorySettings server)
    {
        if (!DeviceDirectoryCatalog.IsValid(server)) throw new InvalidDataException("Invalid Relay server.");
        var next = Servers.ToList();
        int index = next.FindIndex(existing => DeviceDirectoryCatalog.Same(existing, server));
        if (index >= 0)
            next[index] = server with { CertificateSha256 = server.CertificateSha256 ?? next[index].CertificateSha256 };
        else
        {
            if (next.Count >= MaximumServers) throw new InvalidDataException("Relay server list is full.");
            next.Add(server);
        }
        return new(CurrentFormat, next);
    }

    private void Validate()
    {
        if (Servers is null || Servers.Count > MaximumServers ||
            Servers.Any(server => !DeviceDirectoryCatalog.IsValid(server)) ||
            Servers.Select(server => (server.Origin, server.ServerId)).Distinct().Count() != Servers.Count)
            throw new InvalidDataException("Invalid Relay server list.");
    }
}

[JsonSerializable(typeof(RelayServerDocument))]
internal sealed partial class RelayServerJson : JsonSerializerContext;
