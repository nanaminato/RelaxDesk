namespace RelaxDesk.Rendezvous;

// Database overrides are independent. An untouched option still follows deployment configuration.
internal sealed class AccessPolicies
{
    private readonly IConfiguration _configuration;
    private readonly ViewerAccessStore _store;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, bool> _saved;
    private CancellationTokenSource _guestLifetime = new();

    public AccessPolicies(IConfiguration configuration, ViewerAccessStore store)
    {
        _configuration = configuration;
        _store = store;
        _saved = store.ReadPolicies();
    }

    public bool Restricted => Get("RequireViewerInvite");
    public bool Guest => Get("AllowGuestP2P");
    public bool Disabled => _configuration.GetValue<bool>("Access:DisableRelaySessions");
    public CancellationToken GuestLifetime { get { lock (_gate) return _guestLifetime.Token; } }

    private bool Get(string name)
    {
        lock (_gate) return _saved.TryGetValue(name, out var value) ? value : _configuration.GetValue<bool>("Access:" + name);
    }

    public bool Set(string name, bool enabled)
    {
        if (name is not ("RequireViewerInvite" or "AllowGuestP2P")) return false;
        CancellationTokenSource? retired = null;
        lock (_gate)
        {
            if (name == "RequireViewerInvite" && Disabled) return false;
            _store.WritePolicy(name, enabled);
            _saved[name] = enabled;
            if (name == "AllowGuestP2P" && !enabled)
            {
                retired = _guestLifetime;
                _guestLifetime = new();
            }
        }
        retired?.Cancel();
        retired?.Dispose();
        return true;
    }
}

internal sealed partial class ViewerAccessStore
{
    public Dictionary<string, bool> ReadPolicies()
    {
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT name,enabled FROM access_policy";
        using var rows = query.ExecuteReader();
        var result = new Dictionary<string, bool>();
        while (rows.Read()) result.Add(rows.GetString(0), rows.GetBoolean(1));
        return result;
    }

    public void WritePolicy(string name, bool enabled)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO access_policy(name,enabled) VALUES($name,$enabled)
            ON CONFLICT(name) DO UPDATE SET enabled=excluded.enabled
            """;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$enabled", enabled);
        command.ExecuteNonQuery();
    }
}
