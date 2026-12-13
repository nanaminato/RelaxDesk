using System.Security.Authentication;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

public static class QuicRecoveryProtocol
{
    public const string OfferKind = "quic-recovery-offer-v2";
    public const string ResultKind = "quic-recovery-result-v2";
    public const string IceCapability = "ice-recovery-v2";
    public const string IceAfterTcpReconnectCapability = "ice-after-tcp-reconnect-v2";
    public const string DirectAfterTcpReconnectCapability = "quic-after-direct-tcp-reconnect-v1";
    public const string ControlCapability = "quic-control-recovery-v2";
    public const string ControlReadyKind = "quic-control-recovery-ready-v1";
    public const string IceOfferKind = "quic-ice-recovery-offer-v2";
    public const string IceDescriptionKind = "quic-ice-recovery-description-v2";
    public static readonly TimeSpan IceNominationLimit = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan MinimumRetryInterval = TimeSpan.FromSeconds(15);
    public static TimeSpan VideoRetryInterval(long attempt, long stableAttempt = 0) =>
        (stableAttempt > 0 && stableAttempt < attempt ? attempt - stableAttempt : attempt) switch
    {
        1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(10),
        _ => MinimumRetryInterval
    };
    public static TimeSpan DirectControlRetryInterval(long attempt, long lastConfirmedAttempt)
    {
        if (lastConfirmedAttempt <= 0 || attempt <= lastConfirmedAttempt) return MinimumRetryInterval;
        return (attempt - lastConfirmedAttempt) switch
        {
            1 => TimeSpan.FromSeconds(3),
            2 => TimeSpan.FromSeconds(6),
            3 => TimeSpan.FromSeconds(12),
            _ => MinimumRetryInterval
        };
    }
    public static readonly TimeSpan FirstFrameLimit = TimeSpan.FromSeconds(5);

    public static Packet Offer(long attempt, int port, string ticket) =>
        new(OfferKind, Sequence: attempt, QuicPort: port, QuicTicket: ticket);

    public static bool IsOffer(Packet packet, long previousAttempt) =>
        packet.Sequence > 0 && packet.Sequence > previousAttempt &&
        packet.QuicPort is >= 1 and <= 65535 &&
        packet.QuicTicket is { Length: 64 } ticket && ticket.All(char.IsAsciiHexDigit) &&
        packet == Offer(packet.Sequence, packet.QuicPort, ticket);

    public static Packet Result(long attempt, int budget, bool controlReady = false) =>
        new(ResultKind, Code: controlReady ? 1 : 0, Sequence: attempt, Width: budget);

    public static Packet ControlBind(Packet offer) =>
        new("quic-control-recovery-bind-v1", Sequence: offer.Sequence, Text: offer.QuicTicket);

    public static Packet ControlBound(long attempt) => new("quic-control-recovery-bound-v1", Sequence: attempt);
    public static Packet ControlReady(long attempt) => new(ControlReadyKind, Sequence: attempt);

    public static bool IsResult(Packet packet, bool allowControl) =>
        packet.Sequence > 0 && (packet.Code == 0 || allowControl && packet.Code == 1 && packet.Width != 0) &&
        packet == Result(packet.Sequence, packet.Width, packet.Code == 1) &&
        (packet.Width == 0 || QuicDatagramAttachment.ValidBudget(packet.Width));

    public static Packet IceOffer(long attempt, int port, string ticket, string description) =>
        new(IceOfferKind, Sequence: attempt, QuicPort: port, QuicTicket: ticket, Text: description);

    public static bool IsIceOffer(Packet packet, long previousAttempt) =>
        packet.Kind == IceOfferKind && packet.Text is not null &&
        IsOffer(packet with { Kind = OfferKind, Text = null }, previousAttempt) &&
        IceVideoProtocol.FilterDescription(packet.Text) is not null;

    public static Packet IceDescription(long attempt, string? description) =>
        new(IceDescriptionKind, Sequence: attempt, Text: description);

    public static bool IsIceDescription(Packet packet) =>
        packet.Sequence > 0 && packet == IceDescription(packet.Sequence, packet.Text) &&
        (packet.Text is null || IceVideoProtocol.FilterDescription(packet.Text) is not null);

    public static int ReadResult(Packet packet, long attempt, int boundBudget, bool allowControl = false)
    {
        int selected = packet.Width;
        if (packet.Sequence != attempt || !IsResult(packet, allowControl) ||
            (selected != 0 && (!QuicDatagramAttachment.ValidBudget(selected) || selected != boundBudget)))
            throw new AuthenticationException("Invalid QUIC recovery result");
        return selected;
    }
}
