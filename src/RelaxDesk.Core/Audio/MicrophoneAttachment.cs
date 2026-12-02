using System.Security.Authentication;

namespace RelaxDesk.Core;

/// <summary>Binds a dedicated stream after the session transport authenticates its peer.</summary>
public static class MicrophoneAttachment
{
    public const string BindKind = "microphone-bind-v1";
    const string Bound = "microphone-bound-v1";
    const int MessageLimit = 2048;
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(8);

    public static async Task Connect(Stream authenticatedStream, string ticket, CancellationToken cancellation)
    {
        if (ticket is not { Length: 64 } || !ticket.All(char.IsAsciiHexDigit))
            throw new AuthenticationException("Invalid microphone attachment ticket");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(HandshakeTimeout);
        await Wire.Write(authenticatedStream, new(BindKind, Text: ticket), deadline.Token);
        if (await Wire.Read(authenticatedStream, deadline.Token, MessageLimit) != new Packet(Bound))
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
        MicrophoneOffer offer, MicrophoneScope authenticatedScope, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsBinding(request) ||
            !admission.TryAttach(offer, authenticatedScope, request.Text))
            throw new AuthenticationException("Microphone attachment rejected");
        try
        {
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
