using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Audio;

public static class MicrophoneControl
{
    public const string Start = "microphone-start-v1";
    public const string Stop = "microphone-stop-v1";
    public const string Offer = "microphone-offer-v1";
    public const string Status = "microphone-status-v1";
    public const string QueryStatus = "microphone-query-status-v1";

    public static bool IsStatusQuery(Packet packet, long lastRequest) =>
        packet.Sequence > 0 && packet.Sequence > lastRequest &&
        packet == new Packet(QueryStatus, packet.Sequence);

    public static bool IsRequest(Packet packet, long lastStart, long active)
    {
        if (packet.Sequence <= 0 || packet != new Packet(packet.Kind, packet.Sequence)) return false;
        return packet.Kind switch
        {
            Start => active == 0 && packet.Sequence > lastStart,
            Stop => packet.Sequence == active,
            _ => false
        };
    }

    public static bool IsOffer(Packet packet, long active) =>
        active > 0 && packet.Text is { Length: 64 } ticket && ticket.All(char.IsAsciiHexDigit) &&
        packet == new Packet(Offer, active, Text: ticket);

    public static bool IsUnavailableReason(string? reason) =>
        reason is "driver-missing" or "driver-not-started" or "driver-conflict" or
            "driver-status-unavailable" or "host-platform-unsupported" or "isolation-unavailable" or
            "host-desktop-unavailable" or "unavailable";

    public static bool IsStatus(Packet packet, long active) =>
        active > 0 && (IsUnavailableReason(packet.Text) ||
            packet.Text is "stopped" or "denied" or "busy" or "driver-failed" or "timed-out") &&
        packet == new Packet(Status, active, Text: packet.Text);

    public static bool IsReply(Packet packet, long active, bool captureNegotiated, bool diagnosticsAvailable) =>
        (captureNegotiated && IsOffer(packet, active)) ||
        ((captureNegotiated || diagnosticsAvailable) && IsStatus(packet, active));
}
