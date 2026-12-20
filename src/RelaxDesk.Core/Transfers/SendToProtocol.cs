using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transfers;

// Only the opaque, session-local offer and its size travel on control.
// Names are fetched on demand over the authorized file stream.
public static class SendToProtocol
{
    public const string Capability = "send-to-v1";
    public const string OfferKind = "send-to-offer-v1";
    public const int MaximumItems = 64, MaximumOffers = 8;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public static bool Valid(Packet packet) =>
        packet.Text is { } id && ClipboardFiles.IsOfferId(id) &&
        packet.Sequence is > 0 and <= MaximumItems &&
        packet == new Packet(OfferKind, packet.Sequence, Text: id);
}
