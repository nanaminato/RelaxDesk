namespace RelaxDesk.Rendezvous;

internal enum AccessMode { Public, Mixed, Private, P2POnly }

internal sealed class AccessPolicies
{
    private readonly ViewerAccessStore _store;
    private readonly Lock _gate = new();
    private AccessMode _mode;
    private CancellationTokenSource _guestLifetime = new();

    public AccessPolicies(IConfiguration configuration, ViewerAccessStore store)
    {
        _store = store;
        var name = store.ReadMode() ?? configuration["Access:Mode"] ?? nameof(AccessMode.Mixed);
        if (!TryParseMode(name, out _mode)) throw new InvalidOperationException("Invalid Relay access mode");
    }

    public static bool TryParseMode(string name, out AccessMode value) =>
        Enum.TryParse(name, out value) && Enum.IsDefined(value) && name == value.ToString();

    public AccessMode Current { get { lock (_gate) return _mode; } }
    public bool Guest => Current is AccessMode.Mixed or AccessMode.P2POnly;
    public CancellationToken GuestLifetime { get { lock (_gate) return _guestLifetime.Token; } }

    public bool Set(AccessMode mode, AccessMode expected)
    {
        CancellationTokenSource? retired = null;
        lock (_gate)
        {
            if (_mode != expected || !Enum.IsDefined(mode)) return false;
            _store.WriteMode(mode);
            _mode = mode;
            if (!Guest)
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
    public string? ReadMode()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT mode FROM relay_access WHERE slot=1";
        return command.ExecuteScalar() as string;
    }

    public void WriteMode(AccessMode mode)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO relay_access(slot,mode) VALUES(1,$mode)
            ON CONFLICT(slot) DO UPDATE SET mode=excluded.mode
            """;
        command.Parameters.AddWithValue("$mode", mode.ToString());
        command.ExecuteNonQuery();
    }
}
