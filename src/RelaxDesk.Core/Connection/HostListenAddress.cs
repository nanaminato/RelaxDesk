using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace RelaxDesk.Core;

public static class HostListenAddress
{
    public const string AllIPv4 = "0.0.0.0";
    public const string AllIPv6 = "::";

    public static bool TryParse(string value, [NotNullWhen(true)] out IPAddress? address)
    {
        value = value.Trim();
        if (!IPAddress.TryParse(value, out address)) return false;
        if (address.Equals(IPAddress.IPv6Any)) return value == AllIPv6;
        if (address.IsIPv4MappedToIPv6 && address.MapToIPv4().Equals(IPAddress.Any)) return false;
        return !address.Equals(IPAddress.Any) || value == AllIPv4;
    }
}
