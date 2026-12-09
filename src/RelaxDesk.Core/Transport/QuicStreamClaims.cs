using System.Security.Authentication;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

// Binding for the reliable-stream transport probe. The admission owner issues
// these per connection after approval; the QUIC certificate alone grants no channel.
internal sealed class QuicStreamClaims(IReadOnlyDictionary<SessionStreamKind, SessionTicket> tickets)
{
    private const string Claim = "quic-stream-bind-v1";
    private const string Accepted = "quic-stream-bound-v1";

    public static async Task Bind(Stream stream, SessionStreamKind kind, string ticket, CancellationToken cancellation)
    {
        await Wire.Write(stream, new(Claim, Code: (int)kind, Text: ticket), cancellation);
        if (await Wire.Read(stream, cancellation, 2048) != new Packet(Accepted, Code: (int)kind))
            throw new AuthenticationException("QUIC stream binding rejected");
    }

    public async Task<SessionStreamKind> Accept(Stream stream, CancellationToken cancellation)
    {
        var claim = await Wire.Read(stream, cancellation, 2048);
        var kind = (SessionStreamKind)claim.Code;
        if (claim != new Packet(Claim, Code: claim.Code, Text: claim.Text) ||
            !tickets.TryGetValue(kind, out var ticket) || !ticket.Consume(claim.Text, DateTimeOffset.UtcNow))
            throw new AuthenticationException("Invalid or replayed QUIC stream binding");
        await Wire.Write(stream, new(Accepted, Code: claim.Code), cancellation);
        return kind;
    }
}
