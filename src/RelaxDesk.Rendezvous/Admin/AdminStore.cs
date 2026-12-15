using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Rendezvous;

internal sealed partial class ViewerAccessStore
{
    private static readonly PasswordHasher<string> Hasher = new();
    private sealed record Pending(string Identity, long Created, bool Rejected = false);
    private readonly Dictionary<string, Pending> _pending = [];

    public string Bootstrap(bool reset)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO relay_admin(slot,bootstrap,expires,generation) VALUES(1,$hash,$expires,$generation)
            ON CONFLICT(slot) DO UPDATE SET bootstrap=$hash,expires=$expires,generation=$generation,password=NULL
            WHERE password IS NULL OR $reset=1
            """;
        command.Parameters.AddWithValue("$hash", ViewerAccess.Hash(token));
        command.Parameters.AddWithValue("$expires", clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$generation", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$reset", reset);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Administrator already initialized");
        return token;
    }

    public string? Generation()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT generation FROM relay_admin WHERE slot=1 AND password IS NOT NULL";
        return command.ExecuteScalar() as string;
    }

    public string? Login(string user, string password, string? token)
    {
        if (user != "admin" || password is not { Length: >= 12 and <= 256 }) return null;
        using var db = Open();
        using var command = db.CreateCommand();
        if (!string.IsNullOrEmpty(token))
        {
            if (token.Length != 48) return null;
            command.CommandText = """
                UPDATE relay_admin SET password=$password,bootstrap=NULL,expires=NULL
                WHERE slot=1 AND password IS NULL AND bootstrap=$hash AND expires>$now RETURNING generation
                """;
            command.Parameters.AddWithValue("$password", Hasher.HashPassword(user, password));
            command.Parameters.AddWithValue("$hash", ViewerAccess.Hash(token));
            command.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeSeconds());
            return command.ExecuteScalar() as string;
        }
        command.CommandText = "SELECT password,generation FROM relay_admin WHERE slot=1 AND password IS NOT NULL";
        using var reader = command.ExecuteReader();
        if (!reader.Read() || Hasher.VerifyHashedPassword(user, reader.GetString(0), password) == PasswordVerificationResult.Failed)
            return null;
        return reader.GetString(1);
    }

    public object[] Invitations()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT digest,expires FROM viewer_invites WHERE expires>$now ORDER BY expires DESC LIMIT 100";
        command.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        var result = new List<object>();
        while (reader.Read()) result.Add(new { id = reader.GetString(0), expires = reader.GetInt64(1) });
        return result.ToArray();
    }

    public bool Withdraw(string digest)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM viewer_invites WHERE digest=$id";
        command.Parameters.AddWithValue("$id", digest);
        return command.ExecuteNonQuery() == 1;
    }

    private void SweepApprovals()
    {
        foreach (var (code, request) in _pending)
            if (clock.GetElapsedTime(request.Created) >= TimeSpan.FromMinutes(5)) _pending.Remove(code);
    }

    public ApprovalResult? Request(string identity, ViewerApproval input)
    {
        lock (_sync)
        {
            SweepApprovals();
            string code = input.Code;
            string fingerprint = ViewerAccess.Hash(identity);
            if (input.Action == "start" && code.Length == 0)
            {
                code = _pending.FirstOrDefault(p => p.Value.Identity == identity && !p.Value.Rejected).Key;
                if (code is null)
                {
                    if (_pending.Count >= 128) return null;
                    do { code = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)); }
                    while (_pending.ContainsKey(code));
                    if (FindGrant(identity) is not null) return new("approved", code, fingerprint);
                    _pending.Add(code, new(identity, clock.GetTimestamp()));
                }
                return new("pending", code, fingerprint);
            }
            if (input.Action is not ("poll" or "cancel") || code.Length != 8) return null;
            if (FindGrant(identity) is not null) return new("approved", code, fingerprint);
            if (!_pending.TryGetValue(code, out var item) || item.Identity != identity)
                return new("expired", code, fingerprint);
            if (input.Action == "cancel") _pending.Remove(code);
            return new(input.Action == "cancel" ? "cancelled" : item.Rejected ? "rejected" : "pending", code, fingerprint);
        }
    }

    public string? Decide(string action, string code, string fingerprint)
    {
        lock (_sync)
        {
            SweepApprovals();
            if (!_pending.TryGetValue(code, out var item) || item.Rejected) return null;
            var actual = ViewerAccess.Hash(item.Identity);
            if (action == "inspect") return actual;
            if (actual != fingerprint) return null;
            if (action == "reject") _pending[code] = item with { Rejected = true };
            else if (action == "approve")
            {
                using var db = Open();
                using var command = db.CreateCommand();
                command.CommandText = "INSERT OR IGNORE INTO viewer_grants(public_key,grant_id,issued) VALUES($key,$id,$now)";
                command.Parameters.AddWithValue("$key", item.Identity);
                command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                command.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeSeconds());
                if (command.ExecuteNonQuery() != 1) return null;
                _pending.Remove(code);
            }
            else return null;
            return actual;
        }
    }
}
