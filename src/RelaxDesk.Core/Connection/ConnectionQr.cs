using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Core.Connection;

public sealed record ConnectionQrRelay(DeviceDirectorySettings Server, string DeviceId);

public sealed record ConnectionQr(int Port, IReadOnlyList<string> Addresses, ConnectionQrRelay? Relay)
{
    private const string Prefix = "relaxdesk:connect:1:";
    private const int MaxAddresses = 24;
    private const int MaxBytes = 1800;

    public static string[] DirectAddresses(IPAddress listener, IEnumerable<string> localAddresses)
    {
        if (!listener.Equals(IPAddress.Any) && !listener.Equals(IPAddress.IPv6Any))
            return IsPortable(listener) ? [listener.ToString()] : [];

        return localAddresses.Select(address => IPAddress.TryParse(address, out var parsed) ? parsed : null)
            .OfType<IPAddress>()
            .Where(address => address.AddressFamily == listener.AddressFamily && IsPortable(address))
            .Select(address => address.ToString())
            .Distinct(StringComparer.Ordinal)
            .Take(MaxAddresses)
            .ToArray();
    }

    private static bool IsPortable(IPAddress address) =>
        !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any) &&
        !address.Equals(IPAddress.Broadcast) && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast &&
        !address.IsIPv4MappedToIPv6 &&
        (address.AddressFamily == AddressFamily.InterNetworkV6 ? address.ScopeId == 0 : address.GetAddressBytes()[0] < 224);

    public string Encode()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("port", Port);
            writer.WriteStartArray("addresses");
            foreach (var address in Addresses) writer.WriteStringValue(address);
            writer.WriteEndArray();
            if (Relay is { } relay)
            {
                writer.WriteString("server", relay.Server.Origin.AbsoluteUri);
                writer.WriteString("uuid", relay.Server.ServerId);
                writer.WriteString("id", relay.DeviceId);
            }
            writer.WriteEndObject();
        }
        string encoded = Prefix + Encoding.UTF8.GetString(buffer.ToArray());
        if (Parse(encoded) is null) throw new ArgumentException("Invalid RelaxDesk connection QR.");
        return encoded;
    }

    public static ConnectionQr? Parse(string? text)
    {
        if (text is null || text.Length > MaxBytes || !text.StartsWith(Prefix, StringComparison.Ordinal) ||
            Encoding.UTF8.GetByteCount(text) > MaxBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(text[Prefix.Length..], new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("port", out var portValue) ||
                portValue.ValueKind != JsonValueKind.Number || !portValue.TryGetInt32(out int port) || port is < 1 or > 65535 ||
                !root.TryGetProperty("addresses", out var list) || list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() > MaxAddresses) return null;

            var addresses = new List<string>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !IPAddress.TryParse(item.GetString(), out var address) ||
                    !IsPortable(address)) return null;
                string normalized = address.ToString();
                if (!addresses.Contains(normalized, StringComparer.Ordinal)) addresses.Add(normalized);
            }

            ConnectionQrRelay? relay = null;
            bool hasServer = root.TryGetProperty("server", out var server);
            bool hasUuid = root.TryGetProperty("uuid", out var uuid);
            bool hasId = root.TryGetProperty("id", out var id);
            if (hasServer || hasUuid || hasId)
            {
                if (server.ValueKind != JsonValueKind.String || uuid.ValueKind != JsonValueKind.String ||
                    id.ValueKind != JsonValueKind.String || !DeviceDirectoryProtocol.IsDeviceId(id.GetString()) ||
                    DeviceDirectorySettings.Parse(server.GetString()!, uuid.GetString()!) is not { } settings ||
                    settings.Origin.AbsoluteUri.Length > 512) return null;
                relay = new(settings, id.GetString()!);
            }
            return addresses.Count == 0 && relay is null ? null : new(port, addresses, relay);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }
}
