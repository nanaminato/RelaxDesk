using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Audio;

public static class AudioRecoveryProtocol
{
    public const string Capability = "audio-recovery-v1";
    public const string OfferKind = "audio-recovery-offer-v1";
    public const string BindKind = "audio-recovery-bind-v1";
    public const string ApprovedKind = "audio-recovery-approved-v1";
    public const string ProbeAckKind = "audio-datagram-probe-ack-v2";
    public const int ProbeCount = 6;
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(750);
    public static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(8);

    public static TimeSpan UpgradeDelay(int attempts) => TimeSpan.FromSeconds(attempts switch
    {
        <= 0 => 15,
        1 => 30,
        _ => 60
    });

    public static bool IsDatagramOffer(Packet packet) => packet.Width is 1 or 2;

    private static bool ValidTicket(string? ticket) => ticket is { Length: 64 } && ticket.All(char.IsAsciiHexDigit);
    public static bool IsOffer(Packet packet, long previous) =>
        packet.Sequence > previous && packet.Width is >= 0 and <= 2 && ValidTicket(packet.Text) &&
        packet == new Packet(OfferKind, packet.Sequence, Width: packet.Width, Text: packet.Text);
    public static bool IsBinding(Packet packet, long attempt) =>
        attempt > 0 && ValidTicket(packet.Text) && packet == new Packet(BindKind, attempt, Text: packet.Text);
}
