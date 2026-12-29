using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Rendezvous;

internal sealed class DeviceRegistry : IDisposable
{
    private const int MaxDevices = 100_000;
    private readonly FileStream _storeLock;
    private readonly SqliteConnection _database;
    private readonly Func<int> _nextId;

    public Guid ServerId { get; }

    public DeviceRegistry(string path, Func<int>? nextId = null)
    {
        _nextId = nextId ?? (() => RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000));
        _storeLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            _database.Open();
            Execute("""
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA busy_timeout=5000;
                """);
            Execute("""
                CREATE TABLE IF NOT EXISTS identity (slot INTEGER PRIMARY KEY CHECK (slot = 1), server_id TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS viewer_invites (digest TEXT PRIMARY KEY NOT NULL, expires INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS relay_access (
                    slot INTEGER PRIMARY KEY CHECK(slot=1), mode TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS relay_admin (
                    slot INTEGER PRIMARY KEY CHECK(slot=1), password TEXT, bootstrap TEXT, expires INTEGER,
                    generation TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS viewer_grants (
                    public_key TEXT PRIMARY KEY NOT NULL, grant_id TEXT UNIQUE NOT NULL,
                    issued INTEGER NOT NULL, revoked INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS devices (
                    id TEXT PRIMARY KEY NOT NULL, public_key TEXT UNIQUE NOT NULL,
                    host_fingerprint TEXT NOT NULL, revoked INTEGER NOT NULL DEFAULT 0
                );
                """);
            Execute("INSERT OR IGNORE INTO identity VALUES (1, $server)", ("$server", Guid.NewGuid().ToString("N")));
            using var command = Command("SELECT server_id FROM identity WHERE slot = 1");
            ServerId = Guid.ParseExact((string)command.ExecuteScalar()!, "N");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public DeviceDirectoryEntry? Register(string publicKey, string fingerprint)
    {
        using var transaction = _database.BeginTransaction();
        int updated = Execute("UPDATE devices SET host_fingerprint = $fp WHERE public_key = $key AND revoked = 0",
            transaction, ("$key", publicKey), ("$fp", fingerprint));
        if (updated == 1)
        {
            var active = FindActiveCore(publicKey, transaction);
            transaction.Commit();
            return active;
        }

        using (var command = Command("SELECT 1 FROM devices WHERE public_key = $key", transaction, ("$key", publicKey)))
        {
            if (command.ExecuteScalar() is not null) return null;
        }
        using (var command = Command("SELECT COUNT(*) FROM devices", transaction))
        {
            if ((long)command.ExecuteScalar()! >= MaxDevices) return null;
        }
        for (int attempt = 0; attempt < 32; attempt++)
        {
            string id = _nextId().ToString(CultureInfo.InvariantCulture);
            if (Execute("INSERT OR IGNORE INTO devices (id, public_key, host_fingerprint) VALUES ($id, $key, $fp)",
                transaction, ("$id", id), ("$key", publicKey), ("$fp", fingerprint)) == 1)
            {
                transaction.Commit();
                return new(id, publicKey, fingerprint);
            }
        }
        return null;
    }

    public DeviceDirectoryEntry? FindActive(string publicKey) => FindActiveCore(publicKey, transaction: null);

    private DeviceDirectoryEntry? FindActiveCore(string publicKey, SqliteTransaction? transaction)
    {
        using var command = Command("SELECT id, host_fingerprint FROM devices WHERE public_key = $key AND revoked = 0",
            transaction, ("$key", publicKey));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), publicKey, reader.GetString(1)) : null;
    }

    public void Revoke(string publicKey) =>
        Execute("UPDATE devices SET revoked = 1 WHERE public_key = $key", ("$key", publicKey));

    private int Execute(string sql, params (string Name, string Value)[] parameters) =>
        Execute(sql, transaction: null, parameters);

    private int Execute(string sql, SqliteTransaction? transaction, params (string Name, string Value)[] parameters)
    {
        using var command = Command(sql, transaction, parameters);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, params (string Name, string Value)[] parameters) =>
        Command(sql, transaction: null, parameters);

    private SqliteCommand Command(string sql, SqliteTransaction? transaction, params (string Name, string Value)[] parameters)
    {
        var command = _database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    public void Dispose()
    {
        _database.Dispose();
        SqliteConnection.ClearAllPools();
        _storeLock.Dispose();
    }
}
