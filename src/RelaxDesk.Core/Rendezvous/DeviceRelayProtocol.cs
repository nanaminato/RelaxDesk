using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Rendezvous;

public sealed record DeviceRelayTarget(DeviceDirectorySettings Directory, string DeviceId, string HostFingerprint)
{
    public bool MatchesFingerprint(string fingerprint) =>
        string.Equals(fingerprint, HostFingerprint, StringComparison.Ordinal);
}

public sealed record DeviceRelayRequest(Guid ServerId, string DeviceId, string ViewerKey);
public sealed record DeviceRelaySession(string Token, bool CanCancel = false);
public sealed record DeviceRelayOffer(string Ticket, SessionStreamKind Kind);

public static class DeviceRelayProtocol
{
    public const string SessionPath = "/v1/relay/session";
    public const string CancelPath = "/v1/relay/cancel";
    public const string ViewerPath = "/v1/relay/viewer";
    public const string HostSignalPath = "/v1/relay/host";
    public const string HostStreamPath = "/v1/relay/host-stream";
    public const string TokenHeader = "X-RelaxDesk-Relay-Token";
    public const string ChannelHeader = "X-RelaxDesk-Relay-Channel";
    public const string SequenceHeader = "X-RelaxDesk-Relay-Sequence";
    public const string ProofHeader = "X-RelaxDesk-Relay-Proof";
    public const string MediaGrantHeader = "X-RelaxDesk-Media-Grant";

    internal static RelayMediaGrant? ReadMediaGrant(ClientWebSocket socket, Uri origin, HttpMessageInvoker http)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || socket.HttpStatusCode != HttpStatusCode.SwitchingProtocols ||
            socket.HttpResponseHeaders is not { } headers || !headers.TryGetValue(MediaGrantHeader, out var values) ||
            values.Take(2).ToArray() is not [var value] || !DeviceDirectoryProtocol.IsHash(value)) return null;
        return new RelayMediaGrant(origin, value, http);
    }

    public const int BufferSize = 16 * 1024;

    internal static async Task<ClientWebSocket> Open(Uri origin, string path, string token, CancellationToken cancellation,
        SessionStreamKind? kind = null, HttpMessageInvoker? invoker = null, ECDsa? viewerKey = null, long sequence = 0,
        bool classifyAuthenticationFailure = false)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || !DeviceDirectoryProtocol.IsHash(token))
            throw new InvalidDataException("Invalid relay endpoint or ticket");
        var uri = new UriBuilder(new Uri(origin, path)) { Scheme = "wss" }.Uri;
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = classifyAuthenticationFailure || kind == SessionStreamKind.Control;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        socket.Options.SetRequestHeader(TokenHeader, token);
        if (kind is not null) socket.Options.SetRequestHeader(ChannelHeader, kind.Value.ToString());
        if (viewerKey is not null && kind is { } channel)
        {
            socket.Options.SetRequestHeader(SequenceHeader, sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            socket.Options.SetRequestHeader(ProofHeader, SignViewer(viewerKey, token, channel, sequence));
        }
        try
        {
            await socket.ConnectAsync(uri, invoker, cancellation).ConfigureAwait(false);
            return socket;
        }
        catch (WebSocketException error) when (classifyAuthenticationFailure &&
            socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            socket.Dispose();
            throw new AuthenticationException("Device relay rejected the channel upgrade", error);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static string SignViewer(ECDsa key, string token, SessionStreamKind channel, long sequence) =>
        Convert.ToHexString(key.SignData(ViewerTranscript(token, channel, sequence),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public static bool VerifyViewer(ECDsa key, string token, SessionStreamKind channel, long sequence, string? proof) =>
        proof is { Length: 128 } && proof.All(char.IsAsciiHexDigit) && sequence > 0 &&
        key.VerifyData(ViewerTranscript(token, channel, sequence), Convert.FromHexString(proof),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private static byte[] ViewerTranscript(string token, SessionStreamKind channel, long sequence) =>
        Encoding.ASCII.GetBytes(FormattableString.Invariant($"RelaxDesk relay viewer v1\n{token}\n{(int)channel}\n{sequence}"));

    internal static string SignCancellation(ECDsa key, string token) =>
        Convert.ToHexString(key.SignData(CancelTranscript(token),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public static bool VerifyCancellation(ECDsa key, string token, string? proof) =>
        proof is { Length: 128 } && proof.All(char.IsAsciiHexDigit) &&
        key.VerifyData(CancelTranscript(token), Convert.FromHexString(proof),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private static byte[] CancelTranscript(string token) => Encoding.ASCII.GetBytes($"RelaxDesk relay cancel v1\n{token}");
}
