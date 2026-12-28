using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RelaxDesk.Core.Connection;

[JsonConverter(typeof(AddressPreferenceConverter))]
public enum AddressFamilyPreference { PreferIPv6, PreferIPv4, IPv6Only, IPv4Only }

public static class AddressPreference
{
    public static string WireName(this AddressFamilyPreference preference) => preference switch
    {
        AddressFamilyPreference.PreferIPv6 => "preferIPv6",
        AddressFamilyPreference.PreferIPv4 => "preferIPv4",
        AddressFamilyPreference.IPv6Only => "ipv6Only",
        AddressFamilyPreference.IPv4Only => "ipv4Only",
        _ => throw new ArgumentOutOfRangeException(nameof(preference))
    };

    public static bool TryParse(string? value, out AddressFamilyPreference preference)
    {
        switch (value)
        {
            case "preferIPv6": preference = AddressFamilyPreference.PreferIPv6; return true;
            case "preferIPv4": preference = AddressFamilyPreference.PreferIPv4; return true;
            case "ipv6Only": preference = AddressFamilyPreference.IPv6Only; return true;
            case "ipv4Only": preference = AddressFamilyPreference.IPv4Only; return true;
            default: preference = default; return false;
        }
    }

    public static AddressFamilyPreference Parse(string? value) => TryParse(value, out var preference)
        ? preference : throw new InvalidDataException("Missing or invalid addressFamilyPreference");

    public static AddressFamily PreferredFamily(this AddressFamilyPreference preference) => preference switch
    {
        AddressFamilyPreference.PreferIPv6 or AddressFamilyPreference.IPv6Only => AddressFamily.InterNetworkV6,
        AddressFamilyPreference.PreferIPv4 or AddressFamilyPreference.IPv4Only => AddressFamily.InterNetwork,
        _ => throw new ArgumentOutOfRangeException(nameof(preference))
    };

    public static bool Strict(this AddressFamilyPreference preference) =>
        preference is AddressFamilyPreference.IPv4Only or AddressFamilyPreference.IPv6Only;

    public static bool Allows(this AddressFamilyPreference preference, IPAddress? address) =>
        !preference.Strict() || address is not null && HostListenAddress.Normalize(address).AddressFamily == preference.PreferredFamily();

    internal static IPAddress[] Order(this AddressFamilyPreference preference, IEnumerable<IPAddress> addresses) =>
        addresses.Select(HostListenAddress.Normalize).Where(ip => preference.Allows(ip)).Distinct()
            .OrderByDescending(ip => ip.AddressFamily == preference.PreferredFamily()).ToArray();
}

public sealed class AddressPreferenceConverter : JsonConverter<AddressFamilyPreference>
{
    public override AddressFamilyPreference Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && AddressPreference.TryParse(reader.GetString(), out var preference))
            return preference;
        throw new JsonException("Missing or invalid addressFamilyPreference");
    }

    public override void Write(Utf8JsonWriter writer, AddressFamilyPreference value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.WireName());
}
