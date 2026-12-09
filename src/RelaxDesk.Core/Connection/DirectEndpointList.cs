namespace RelaxDesk.Core.Connection;

public static class DirectEndpointList
{
    public const int MaximumAdditional = 15;
    public const int MaximumTextLength = 4096;

    public static bool TryParseSingle(string text, out ConnectionEndpoint? endpoint)
    {
        endpoint = null;
        if (!TryParse(text, null, out var entries) || entries.Length != 1) return false;
        endpoint = entries[0];
        return true;
    }

    public static bool IsValidSelection(ConnectionPathPreference preference, ConnectionEndpoint? endpoint) =>
        preference == ConnectionPathPreference.SpecifiedDirect
            ? endpoint is not null && ConnectionHistory.TryEndpoint(endpoint.Address, endpoint.Port, out var canonical) &&
                canonical == endpoint
            : endpoint is null;

    public static bool TryParse(string text, ConnectionEndpoint? primary, out ConnectionEndpoint[] endpoints)
    {
        endpoints = [];
        if (text.Length > MaximumTextLength) return false;
        var entries = new List<ConnectionEndpoint>();
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = line.LastIndexOf(':');
            if (separator <= 0 || !int.TryParse(line.AsSpan(separator + 1), out int port)) return false;
            string host = line[..separator];
            if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
            if (!ConnectionHistory.TryEndpoint(host, port, out var endpoint) ||
                endpoint == primary || entries.Contains(endpoint) || entries.Count == MaximumAdditional)
                return false;
            entries.Add(endpoint);
        }
        endpoints = entries.ToArray();
        return true;
    }
}
