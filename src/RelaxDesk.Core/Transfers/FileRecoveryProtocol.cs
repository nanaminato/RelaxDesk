using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transfers;

public static class FileRecoveryProtocol
{
    public const string Capability = "file-recovery-v1";
    public const string OfferKind = "file-recovery-offer-v1";
    public const string BindKind = "file-recovery-bind-v1";
    public const string ApprovedKind = "file-recovery-approved-v1";
    public static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(8);

    private static bool ValidTicket(string? ticket) => ticket is { Length: 64 } && ticket.All(char.IsAsciiHexDigit);
    public static bool IsOffer(Packet packet) =>
        ValidTicket(packet.Text) && packet == new Packet(OfferKind, 1, Text: packet.Text);
    public static bool IsBinding(Packet packet) =>
        ValidTicket(packet.Text) && packet == new Packet(BindKind, 1, Text: packet.Text);
}
