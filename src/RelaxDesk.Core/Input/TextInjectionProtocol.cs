using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Input;

public static class TextInjectionProtocol
{
    public const string Capability = "text-injection-policy-v1";
    public const string StatusKind = "text-injection-status-v1";

    public const string ModeAuto = "auto";
    public const string ModeScancodePreferred = "scancode-preferred";
    public const string ModeUnicode = "unicode";

    public const string StatusScancode = "scanned";
    public const string StatusUnicodeFallback = "unicode-fallback";
    public const string StatusUnavailable = "unavailable";

    public static bool IsValidMode(string? mode) =>
        mode is ModeAuto or ModeScancodePreferred or ModeUnicode;

    public static bool IsValidStatus(string? status) =>
        status is StatusScancode or StatusUnicodeFallback or StatusUnavailable;

    public static Packet StatusPacket(long sequence, string status)
    {
        if (sequence <= 0 || !IsValidStatus(status))
            throw new InvalidDataException("Invalid text injection status");
        return new Packet(StatusKind, sequence, Text: status);
    }

    public static bool ValidStatusPacket(Packet? packet) =>
        packet is not null
        && packet.Kind == StatusKind
        && packet.Sequence > 0
        && IsValidStatus(packet.Text)
        && packet == new Packet(StatusKind, packet.Sequence, Text: packet.Text);
}
