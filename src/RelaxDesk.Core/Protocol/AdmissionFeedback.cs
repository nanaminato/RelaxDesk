using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Core.Protocol;

/// <summary>Negotiated terminal errors on the authenticated control stream. Never send exception text.</summary>
public readonly struct AdmissionFeedback(Stream stream, bool enabled)
{
    public const string Capability = "admission-error-v1";
    public const string Receipt = "admission-error-received-v1";
    public const string Locked = "windows-locked";
    public const string SignInDenied = "windows-signin-denied";
    public const string ApprovalTimeout = "approval-timeout";
    public const string DisplayUnavailable = "display-unavailable";
    public const string SessionInactive = "session-inactive";
    public const string DesktopUnavailable = "admission-desktop-unavailable-v5";

    public static AdmissionFeedback FromRequest(Stream stream, Packet request) =>
        new(stream, request.Kind == FullControlProtocol.PasswordRequest &&
            request.Capabilities?.Contains(Capability) == true);

    private static string Legacy(string code) => code switch
    {
        Locked or SessionInactive or DisplayUnavailable => DesktopUnavailable,
        SignInDenied or ApprovalTimeout => "denied-v2",
        "denied-v2" or DesktopUnavailable or "admission-busy-v5" or "admission-pending-v5"
            or "admission-rate-limited-v5" or "admission-stale-v5" or "admission-rdp-taken-over-v1"
            or "admission-rdp-takeover-failed-v1" or FullControlProtocol.PasswordRejected
            or FullControlProtocol.InputUnavailable or FullControlProtocol.UpdateRequired
            or FullControlProtocol.LockedConsoleUnsupported or FullControlProtocol.LockedConsoleOccupied
            or TotpExchange.Rejected or VideoSettingsProtocol.PolicyUnavailableKind => code,
        _ => throw new InvalidDataException("Invalid admission error code")
    };

    public async Task Reject(string code, CancellationToken cancellation)
    {
        string legacy = Legacy(code);
        if (!enabled)
        {
            await Wire.Write(stream, new(legacy), cancellation);
            return;
        }

        // A relay may abort outstanding WebSocket reads when the local Host closes TCP.
        // Keep the tunnel open until the Viewer has actually received the rejection.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        await Wire.Write(stream, new(Capability, Text: code), deadline.Token);
        var reply = await Wire.Read(stream, deadline.Token, 2048);
        if (reply != new Packet(Receipt)) throw new InvalidDataException("Invalid admission error receipt");
    }

    public async Task<Packet> Read(CancellationToken cancellation, int maximumLength = Wire.Limit)
    {
        var packet = await Wire.Read(stream, cancellation, maximumLength);
        if (packet.Kind != Capability) return packet;
        if (!enabled || packet.Text is not { Length: > 0 and <= 80 } code || packet != new Packet(Capability, Text: code))
            throw new InvalidDataException("Invalid admission error");
        string legacy = Legacy(code);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try { await Wire.Write(stream, new(Receipt), deadline.Token); }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The authenticated reason remains valid even if the receipt cannot be delivered.
        }
        if (legacy != code) throw new HostAdmissionException(code);
        return new Packet(legacy);
    }
}
