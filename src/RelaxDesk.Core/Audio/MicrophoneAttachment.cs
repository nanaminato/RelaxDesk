using System.Security.Authentication;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Audio;

/// <summary>Binds a dedicated stream after the session transport authenticates its peer.</summary>
public static class MicrophoneAttachment
{
    public const string BindKind = "microphone-bind-v1";
    private const string Bound = "microphone-bound-v1";
    public const string Challenge = "microphone-challenge-v1";
    public const string Proof = "microphone-proof-v1";
    private const int MessageLimit = 2048;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(8);

    public static async Task Connect(Stream authenticatedStream, string ticket, CancellationToken cancellation,
        Func<byte[], byte[]>? signChallenge = null)
    {
        if (ticket is not { Length: 64 } || !ticket.All(char.IsAsciiHexDigit))
            throw new AuthenticationException("Invalid microphone attachment ticket");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(HandshakeTimeout);
        await Wire.Write(authenticatedStream, new(BindKind, Text: ticket), deadline.Token);
        var reply = await Wire.Read(authenticatedStream, deadline.Token, MessageLimit);
        if (signChallenge is not null && reply.Data is { Length: 32 } nonce &&
            reply == new Packet(Challenge, Data: nonce))
        {
            await Wire.Write(authenticatedStream, new(Proof, Data: signChallenge(nonce)), deadline.Token);
            reply = await Wire.Read(authenticatedStream, deadline.Token, MessageLimit);
        }
        if (reply != new Packet(Bound))
            throw new AuthenticationException("Microphone attachment rejected");
    }

    public static async Task Accept(Stream authenticatedStream, MicrophoneAdmission admission, MicrophoneOffer offer,
        MicrophoneScope authenticatedScope, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(HandshakeTimeout);
        var request = await Wire.Read(authenticatedStream, deadline.Token, MessageLimit);
        await Confirm(authenticatedStream, request, admission, offer, authenticatedScope, deadline.Token);
    }

    public static async Task Confirm(Stream authenticatedStream, Packet request, MicrophoneAdmission admission,
        MicrophoneOffer offer, MicrophoneScope authenticatedScope, CancellationToken cancellation,
        Func<CancellationToken, Task>? authorize = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsBinding(request) ||
            !admission.TryAttach(offer, authenticatedScope, request.Text))
            throw new AuthenticationException("Microphone attachment rejected");
        try
        {
            if (authorize is not null) await authorize(cancellation);
            await Wire.Write(authenticatedStream, new(Bound), cancellation);
        }
        catch
        {
            // The attachment owner releases the lease after closing the stream.
            admission.Revoke(offer);
            throw;
        }
    }

    public static bool IsBinding(Packet request) =>
        request.Text is { Length: 64 } ticket && ticket.All(char.IsAsciiHexDigit) &&
        request == new Packet(BindKind, Text: ticket);
}
