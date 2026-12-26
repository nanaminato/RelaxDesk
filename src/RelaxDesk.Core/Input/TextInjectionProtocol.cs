using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Input;

public static class TextInjectionProtocol
{
    public const string Capability = "text-injection-policy-v1";
    public const string ResultCapability = "text-injection-result-v1";
    public const string StatusPartial = "partial";
    public const string StatusRejected = "rejected";
    public const string StatusUnknown = "unknown";
    public const string StatusUnicode = "unicode";
    public const string StatusKind = "text-injection-status-v1";

    public const string ModeAuto = "auto";
    public const string ModeScancodePreferred = "scancode-preferred";
    public const string ModeUnicode = "unicode";

    public const string StatusScancode = "scanned";
    public const string StatusUnicodeFallback = "unicode-fallback";
    public const string StatusUnavailable = "unavailable";

    public static (bool Policy, bool Results) Negotiate(Packet hello, bool lockedConsole, bool workerSupportsPolicy)
    {
        bool policy = !lockedConsole && workerSupportsPolicy && hello.InputVersion == InputProtocol.Version &&
            hello.Capabilities?.Count(c => c == Capability) == 1;
        return (policy, policy && hello.Capabilities?.Count(c => c == ResultCapability) == 1);
    }

    public static bool IsValidMode(string? mode) =>
        mode is ModeAuto or ModeScancodePreferred or ModeUnicode;

    public static bool IsValidStatus(string? status, bool detailed = false) =>
        status is StatusScancode or StatusUnicodeFallback or StatusUnavailable ||
        detailed && status is StatusPartial or StatusRejected or StatusUnknown or StatusUnicode;

    public static Packet StatusPacket(long sequence, string status, bool detailed = false)
    {
        if (sequence <= 0 || !IsValidStatus(status, detailed))
            throw new InvalidDataException("Invalid text injection status");
        return new Packet(StatusKind, sequence, Text: status);
    }

    public static bool ValidStatusPacket(Packet? packet, bool detailed = false) =>
        packet is not null
        && packet.Kind == StatusKind
        && packet.Sequence > 0
        && IsValidStatus(packet.Text, detailed)
        && packet == new Packet(StatusKind, packet.Sequence, Text: packet.Text);
}
