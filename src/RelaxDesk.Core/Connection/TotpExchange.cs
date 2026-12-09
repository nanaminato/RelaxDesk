using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Connection;

public sealed record TotpAnswer(string Code, bool RememberDevice)
{
    public override string ToString() => "Authenticator response (code redacted)";
}

public static class TotpExchange
{
    public const string Challenge = "totp-challenge-v1";
    public const string Response = "totp-response-v1";
    public const string Accepted = "totp-accepted-v1";
    public const string Rejected = "totp-rejected-v1";
    public const string Cancelled = "totp-cancelled-v1";
    public const int MaximumPacketBytes = 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static bool IsCode(string? code) =>
        code is { Length: 6 } && code.All(char.IsAsciiDigit);

    public static Packet CreateChallenge() => new(Challenge, Data: RandomNumberGenerator.GetBytes(32));

    public static byte[] ReadChallenge(Packet packet)
    {
        if (packet.Data is not { Length: 32 } nonce || packet != new Packet(Challenge, Data: nonce))
            throw new AuthenticationException("Invalid TOTP challenge.");
        return nonce;
    }

    public static Packet CreateResponse(byte[] nonce, TotpAnswer answer)
    {
        if (nonce.Length != 32 || !IsCode(answer.Code))
            throw new AuthenticationException("Invalid TOTP answer.");
        return new(Response, Data: nonce, Text: answer.Code, Code: answer.RememberDevice ? 1 : 0);
    }

    public static TotpAnswer? ReadResponse(Packet packet, byte[] nonce)
    {
        if (packet == new Packet(Cancelled))
            return null;
        if (packet.Data is not { Length: 32 } echoed ||
            !CryptographicOperations.FixedTimeEquals(nonce, echoed) ||
            !IsCode(packet.Text) || packet.Code is not (0 or 1) ||
            packet != new Packet(Response, Data: echoed, Text: packet.Text, Code: packet.Code))
            throw new AuthenticationException("Invalid TOTP response.");
        return new(packet.Text!, packet.Code == 1);
    }
}
