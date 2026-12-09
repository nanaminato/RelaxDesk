using System.Security.Cryptography;
using System.Text;

namespace RelaxDesk.Core.Connection;

public sealed class SessionTicket
{
    private readonly object _sync = new();
    private readonly DateTimeOffset _expires;
    private bool _used;
    public string Value { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public SessionTicket(DateTimeOffset expires) => this._expires = expires;
    public bool Consume(string? supplied, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_used || now >= _expires || supplied is null || supplied.Length != Value.Length) return false;
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), Encoding.ASCII.GetBytes(Value))) return false;
            _used = true; return true;
        }
    }
}
