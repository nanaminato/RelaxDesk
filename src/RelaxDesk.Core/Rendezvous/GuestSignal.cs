using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Rendezvous;

// One socket per offer. The expected message type is determined by the state,
// never by a routing field supplied by the peer.
public static class GuestSignal
{
    public const string HostPath = "/v1/guest-p2p/host";
    public const string ViewerPath = "/v1/guest-p2p/viewer";
    public const string Protocol = "relaxdesk.guest.v1";
    public sealed record Start(string DeviceId, string PublicKey, byte[] Proof);
    public sealed record Offer(string Nonce, Start Request);
    public sealed record Accept(string PublicKey, string Fingerprint, byte[] TransportCertificate, byte[] Proof);
    public sealed record Candidates(string Description, byte[] Proof);
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static string Nonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static byte[] Digest(Guid server, string step, params object[] fields) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Protocol, server, step, fields }, Options));

    public static byte[] Sign(ECDsa key, byte[] digest) => key.SignHash(digest);

    public static void Verify(string key, byte[] digest, byte[] proof)
    {
        if (key is not { Length: > 0 and <= 160 } || proof is not { Length: 64 })
            throw new InvalidDataException("Missing guest proof");
        using var identity = DeviceIdentity.Import(key);
        if (!identity.VerifyHash(digest, proof)) throw new InvalidDataException("Invalid guest proof");
    }

    public static void ValidateStart(Guid server, string role, string nonce, Start request)
    {
        if (!DeviceDirectoryProtocol.IsDeviceId(request.DeviceId) || !DeviceDirectoryProtocol.IsHash(nonce))
            throw new InvalidDataException("Invalid guest request");
        Verify(request.PublicKey, Digest(server, role, nonce, request.DeviceId, request.PublicKey), request.Proof);
    }

    public static void ValidateCandidates(Guid server, string role, string key, byte[] binding, Candidates message)
    {
        if (message.Description is not { Length: > 0 and < 4096 } ||
            PublicDescription(message.Description) != message.Description)
            throw new InvalidDataException("Invalid guest candidates");
        Verify(key, Digest(server, role, binding, message.Description), message.Proof);
    }

    // Accept only the canonical subset produced by our ICE parser. Remove
    // private candidates before sending anything to the rendezvous server.
    public static string? PublicDescription(string description)
    {
        string? clean = IceVideoProtocol.FilterDescription(description);
        if (clean is null) return null;
        var lines = clean.Split("\r\n").Where(line => !line.StartsWith("a=candidate:", StringComparison.Ordinal) ||
            IsPublic(IPAddress.Parse(line.Split(' ')[4])));
        return IceVideoProtocol.FilterDescription(string.Join("\r\n", lines));
    }

    private static readonly IPNetwork[] Excluded = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(IPNetwork.Parse).ToArray();

    private static bool IsPublic(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork ||
            (address.ScopeId == 0 && (address.GetAddressBytes()[0] & 0xe0) == 0x20)) &&
        !Excluded.Any(net => net.Contains(address));

    public sealed class Wire(WebSocket socket)
    {
        private int _remaining = 12 * 1024;
        private int _sent = 12 * 1024;

        public async Task Send<T>(T message, CancellationToken ct)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, Options);
            if (bytes.Length > 8192 || (_sent -= bytes.Length) < 0)
                throw new InvalidDataException("Guest send budget exceeded");
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }

        public async Task<T> Read<T>(CancellationToken ct) where T : class
        {
            byte[] buffer = new byte[Math.Min(8192, _remaining)];
            int length = 0;
            for (int part = 0; part < 32 && length < buffer.Length; part++)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
                if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Expected guest text");
                length += result.Count;
                if (!result.EndOfMessage) continue;
                _remaining -= length;
                return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), Options)
                    ?? throw new InvalidDataException("Empty guest message");
            }
            throw new InvalidDataException("Guest message exceeded limit");
        }
    }
}
