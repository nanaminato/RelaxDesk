using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RelaxDesk.Core.Connection;

public sealed record ConnectionEndpoint(string Address,int Port)
{
    public override string ToString()=>Address.Contains(':')?$"[{Address}]:{Port}":$"{Address}:{Port}";
}
public static class ConnectionHistory
{
    public const int Capacity=20,MaximumBytes=16*1024;

    private sealed record Document(int Format,ConnectionEndpoint[] Entries);

    private static readonly JsonSerializerOptions Options=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,AllowDuplicateProperties=false};
    public static ConnectionEndpoint Endpoint(string? address,int port)
    {
        return TryEndpoint(address, port, out var endpoint) ? endpoint : throw new InvalidDataException("Invalid connection endpoint");
    }
    public static bool TryEndpoint(string? address, int port, [NotNullWhen(true)] out ConnectionEndpoint? endpoint)
    {
        endpoint = null;
        if (address is null || address.Length is < 1 or > 254 || port is < 1 or > 65535) return false;
        if (IPAddress.TryParse(address, out var ip))
        {
            if (ip.Equals(IPAddress.IPv6Any) || (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).Equals(IPAddress.Any)) return false;
            endpoint = new(ip.ToString(), port);
            return true;
        }
        string name;
        try { name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(address).ToLowerInvariant(); }
        catch (ArgumentException) { return false; }
        if (name.Length > 254 || Uri.CheckHostName(name) != UriHostNameType.Dns) return false;
        endpoint = new(name, port);
        return true;
    }
    public static bool IsCanonicalEndpoint(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        int separator = value.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(value.AsSpan(separator + 1), out int port)) return false;
        return TryEndpoint(value[..separator], port, out var endpoint) && endpoint.ToString() == value;
    }

    private static ConnectionEndpoint[] Validate(ConnectionEndpoint[] entries)
    {
        if(entries.Length>Capacity)throw new InvalidDataException("History limit exceeded");
        var result=entries.Select(entry=>entry is null?throw new InvalidDataException("Null history endpoint"):Endpoint(entry.Address,entry.Port)).ToArray();
        if(result.Distinct().Count()!=result.Length)throw new InvalidDataException("Duplicate history endpoints");return result;
    }
    public static ConnectionEndpoint[] Decode(byte[] bytes)
    {
        if(bytes.Length is <2 or >MaximumBytes)throw new InvalidDataException("History document limit");
        var document=JsonSerializer.Deserialize<Document>(bytes,Options);
        if(document is null||document.Format!=1||document.Entries is null)throw new InvalidDataException("Invalid history format");return Validate(document.Entries);
    }
    public static byte[] Encode(ConnectionEndpoint[] entries)=>JsonSerializer.SerializeToUtf8Bytes(new Document(1,Validate(entries)),Options);
    public static ConnectionEndpoint[] Remember(ConnectionEndpoint[] entries,string address,int port)
    {
        var selected=Endpoint(address,port);return new[]{selected}.Concat(Validate(entries).Where(entry=>entry!=selected)).Take(Capacity).ToArray();
    }
}
