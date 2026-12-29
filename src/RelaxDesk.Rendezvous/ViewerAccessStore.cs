using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Rendezvous;

internal sealed partial class ViewerAccessStore(string database, TimeProvider clock) : IDisposable
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, long> _challenges = new(StringComparer.Ordinal);
    private readonly string _connectionString = new SqliteConnectionStringBuilder
        { DataSource = database, Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 5, Pooling = true }.ToString();
    private int _walInitialized;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = Interlocked.Exchange(ref _walInitialized, 1) == 0
            ? "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;"
            : "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public void Dispose() => SqliteConnection.ClearAllPools();

    public string Issue()
    {
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            DELETE FROM viewer_invites WHERE expires <= $now;
            INSERT INTO viewer_invites(digest,expires) VALUES($hash,$expiry);
            """;
        var now = clock.GetUtcNow();
        command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$expiry", now.AddMinutes(30).ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$hash", ViewerAccess.Hash(secret));
        command.ExecuteNonQuery();
        return secret;
    }

    private bool Redeem(string code, string identity)
    {
        if (code is not { Length: 32 } || !code.All(char.IsAsciiHexDigit)) return false;
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var consume = db.CreateCommand();
        consume.Transaction = transaction;
        consume.CommandText = "DELETE FROM viewer_invites WHERE digest=$hash AND expires > $now";
        consume.Parameters.AddWithValue("$hash", ViewerAccess.Hash(code));
        consume.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeSeconds());
        if (consume.ExecuteNonQuery() != 1) return false;
        using var grant = db.CreateCommand();
        grant.Transaction = transaction;
        grant.CommandText = "INSERT OR IGNORE INTO viewer_grants(public_key,grant_id,issued) VALUES($key,$id,$now)";
        grant.Parameters.AddWithValue("$key", identity);
        grant.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        grant.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeSeconds());
        if (grant.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    public IEnumerable<(string Id, string Fingerprint, DateTimeOffset Issued)> Active()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT grant_id,public_key,issued FROM viewer_grants WHERE revoked=0 ORDER BY issued";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), ViewerAccess.Hash(reader.GetString(1)),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)));
    }

    public bool Revoke(string id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE viewer_grants SET revoked=1 WHERE grant_id=$id AND revoked=0";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() == 1;
    }

    public IEnumerable<string> Inactive(IEnumerable<string> ids)
    {
        var list = ids as IReadOnlyList<string> ?? ids.ToArray();
        if (list.Count == 0) return [];
        var active = new HashSet<string>(StringComparer.Ordinal);
        using var db = Open();
        const int chunkSize = 500;
        for (int offset = 0; offset < list.Count; offset += chunkSize)
        {
            int count = Math.Min(chunkSize, list.Count - offset);
            using var command = db.CreateCommand();
            var names = new string[count];
            for (int i = 0; i < count; i++)
            {
                string param = $"$p{i}";
                names[i] = param;
                command.Parameters.AddWithValue(param, list[offset + i]);
            }
            command.CommandText = $"SELECT grant_id FROM viewer_grants WHERE revoked = 0 AND grant_id IN ({string.Join(',', names)})";
            using var reader = command.ExecuteReader();
            while (reader.Read()) active.Add(reader.GetString(0));
        }
        var inactive = new List<string>();
        for (int i = 0; i < list.Count; i++)
        {
            if (!active.Contains(list[i])) inactive.Add(list[i]);
        }
        return inactive;
    }

    private string? FindGrant(string identity)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT grant_id FROM viewer_grants WHERE public_key=$key AND revoked=0";
        command.Parameters.AddWithValue("$key", identity);
        return command.ExecuteScalar() as string;
    }

    private bool Verify(HttpContext context, Guid server, string path, string subject, string ephemeral,
        out string identity)
    {
        identity = "";
        var headers = context.Request.Headers;
        string nonce = headers[ViewerAccess.ChallengeHeader].ToString();
        lock (_sync)
        {
            var now = clock.GetTimestamp();
            bool Expired(long stamp) => clock.GetElapsedTime(stamp, now) >= TimeSpan.FromSeconds(30);
            if (nonce.Length == 0)
            {
                foreach (var entry in _challenges)
                    if (Expired(entry.Value)) _challenges.Remove(entry.Key);
                if (_challenges.Count >= 2048) return false;
                nonce = GuestSignal.Nonce();
                _challenges.Add(nonce, now);
                context.Response.Headers[ViewerAccess.ChallengeHeader] = $"{server:N}.{nonce}";
                return false;
            }
            if (!_challenges.Remove(nonce, out var issued) || Expired(issued)) return false;
        }
        string candidate = headers[ViewerAccess.IdentityHeader].ToString();
        string proof = headers[ViewerAccess.SignatureHeader].ToString();
        if (proof.Length != 88 || candidate.Length is 0 or > 160) return false;
        bool redeem = path == ViewerAccess.RedeemPath;
        try
        {
            using var key = DeviceIdentity.Import(candidate);
            if (!key.VerifyData(ViewerAccess.Transcript(server, nonce, path, redeem ? ViewerAccess.Hash(subject) : subject,
                ephemeral, candidate), Convert.FromBase64String(proof), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return false;
        }
        catch (Exception error) when (error is CryptographicException or FormatException) { return false; }
        identity = candidate;
        return true;
    }

    public bool Authorize(HttpContext context, Guid server, string path, string subject, string ephemeral = "")
    {
        if (!Verify(context, server, path, subject, ephemeral, out string identity)) return false;
        if (path == ViewerAccess.ApprovalPath)
        {
            context.Items[typeof(ViewerApproval)] = identity;
            return true;
        }
        if (path == ViewerAccess.RedeemPath) return Redeem(subject, identity);
        if (FindGrant(identity) is not { } grant) return false;
        context.Items[typeof(ViewerAccessStore)] = grant;
        return true;
    }

    public ViewerAccessState? ViewerStatus(HttpContext context, Guid server)
    {
        if (!Verify(context, server, ViewerAccess.StatusPath, "", "", out string identity)) return null;
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT revoked FROM viewer_grants WHERE public_key=$key";
        command.Parameters.AddWithValue("$key", identity);
        return command.ExecuteScalar() switch
        {
            null => ViewerAccessState.Inactive,
            long revoked => revoked == 0 ? ViewerAccessState.Active : ViewerAccessState.Revoked,
            _ => null
        };
    }
}
