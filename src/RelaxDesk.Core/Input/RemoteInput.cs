using System.Text;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Input;

public sealed record RemoteInput(string Kind, int VirtualKey = 0, int ScanCode = 0, bool Extended = false, bool Up = false,
    int RepeatCount = 1, bool Repeat = false, int X = 0, int Y = 0, int Button = 0, int WheelX = 0, int WheelY = 0, string? Text = null, int Display = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TextMode = null)
{
    public override string ToString() => $"RemoteInput kind={Kind} (key/text/position redacted)";
}

public static class InputProtocol
{
    public const int Version = 2, MaximumTextUnits = 1024, MaximumRepeat = 32, MaximumMessageRepeats = 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool TextValid(string? text)
    {
        if (text is not { Length: > 0 and <= MaximumTextUnits }) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\0' || (c < 32 && c is not ('\r' or '\n' or '\t'))) return false;
        }
        try { return Utf8.GetByteCount(text) <= 4 * MaximumTextUnits; }
        catch (EncoderFallbackException) { return false; }
    }

    public static bool Valid(RemoteInput? input)
    {
        if (input is null || input.Display != 0) return false;
        return input.Kind switch
        {
            "key" => input.VirtualKey is >= 1 and <= 254 and not (0xE5 or 0xE7)
                && input.ScanCode is >= 0 and <= 255
                && input.RepeatCount is >= 1 and <= MaximumRepeat
                && (!input.Up || !input.Repeat && input.RepeatCount == 1)
                && input.X == 0 && input.Y == 0 && input.Button == 0 && input.WheelX == 0 && input.WheelY == 0 && input.Text is null && input.TextMode is null,
            "move" => input.X is >= 0 and <= 65535 && input.Y is >= 0 and <= 65535
                && input.VirtualKey == 0 && input.ScanCode == 0 && !input.Extended && !input.Up && input.RepeatCount == 1 && !input.Repeat
                && input.Button == 0 && input.WheelX == 0 && input.WheelY == 0 && input.Text is null && input.TextMode is null,
            "button" => input.Button is >= 1 and <= 5
                && input.VirtualKey == 0 && input.ScanCode == 0 && !input.Extended && input.RepeatCount == 1 && !input.Repeat
                && input.X == 0 && input.Y == 0 && input.WheelX == 0 && input.WheelY == 0 && input.Text is null && input.TextMode is null,
            "wheel" => (input.WheelX != 0 || input.WheelY != 0)
                && input.WheelX is >= -32768 and <= 32767 && input.WheelY is >= -32768 and <= 32767
                && input.VirtualKey == 0 && input.ScanCode == 0 && !input.Extended && !input.Up && input.RepeatCount == 1 && !input.Repeat
                && input.X == 0 && input.Y == 0 && input.Button == 0 && input.Text is null && input.TextMode is null,
            "text" => TextValid(input.Text)
                && (input.TextMode is null || TextInjectionProtocol.IsValidMode(input.TextMode))
                && input.VirtualKey == 0 && input.ScanCode == 0 && !input.Extended && !input.Up && input.RepeatCount == 1 && !input.Repeat
                && input.X == 0 && input.Y == 0 && input.Button == 0 && input.WheelX == 0 && input.WheelY == 0,
            "release" or "sas" => input.VirtualKey == 0 && input.ScanCode == 0 && !input.Extended && !input.Up && input.RepeatCount == 1 && !input.Repeat
                && input.X == 0 && input.Y == 0 && input.Button == 0 && input.WheelX == 0 && input.WheelY == 0 && input.Text is null && input.TextMode is null,
            _ => false
        };
    }

    public static bool ValidPacket(Packet packet, bool displayVersion = false, bool allowTextMode = true) =>
        packet.Kind == "input-v2"
        && packet.Sequence > 0
        && Valid(packet.Input)
        && (allowTextMode || packet.Input!.TextMode is null)
        && (displayVersion ? packet.DisplayGeneration is >= 1 and <= 1_000_000 : packet.DisplayGeneration == 0)
        && (packet.DisplayId is null || displayVersion && packet.DisplayId is { Length: > 0 and <= 32 } id && id != "all" && packet.Input!.Kind is not ("sas" or "release"))
        && packet.HasOnlyInputV2Fields();

    public static Packet Encode(RemoteInput input, long sequence, long displayGeneration = 0, string? displayId = null)
    {
        var packet = new Packet("input-v2", sequence, Input: input, DisplayGeneration: displayGeneration, DisplayId: displayId);
        if (!ValidPacket(packet, displayGeneration != 0)) throw new InvalidDataException("Invalid extended input");
        return packet;
    }

    public static int ResolveKey(int key, int scan, bool extended) => key switch
    {
        0x10 => scan == 0x36 ? 0xA1 : 0xA0,
        0x11 => extended ? 0xA3 : 0xA2,
        0x12 => extended ? 0xA5 : 0xA4,
        _ => key
    };

    public static RemoteInput[] KeyMessage(int key, long flags, bool up)
    {
        int scan = (int)((flags >> 16) & 255);
        bool extended = (flags & (1L << 24)) != 0;
        key = ResolveKey(key, scan, extended);
        switch (key)
        {
            // Pause has an E1 sequence, not the ordinary E0 + make-code encoding.
            case 0x13:
                scan = 0;
                extended = false;
                break;
            // Windows WH_KEYBOARD_LL sets LLKHF_EXTENDED on Right Shift (0xA1 / scan 0x36),
            // whereas WM_KEYDOWN and SendInput treat scan 0x36 as non-extended.
            case 0xA1:
                extended = false;
                break;
        }

        int count = up ? 1 : Math.Max(1, (int)(flags & 65535));
        if (count > MaximumMessageRepeats) throw new InvalidDataException("Keyboard repeat backlog exceeds bound");
        bool repeat = !up && (flags & (1L << 30)) != 0;
        if (count <= MaximumRepeat)
        {
            var single = new RemoteInput("key", VirtualKey: key, ScanCode: scan, Extended: extended, Up: up, RepeatCount: count, Repeat: repeat);
            return Valid(single) ? [single] : [];
        }
        var result = new List<RemoteInput>((count + MaximumRepeat - 1) / MaximumRepeat);
        while (count > 0)
        {
            int part = Math.Min(count, MaximumRepeat);
            var input = new RemoteInput("key", VirtualKey: key, ScanCode: scan, Extended: extended, Up: up, RepeatCount: part, Repeat: repeat);
            if (!Valid(input)) return [];
            result.Add(input);
            count -= part;
            repeat = true;
        }
        return result.ToArray();
    }
}

// Viewer state only. Repeats still travel, but release state has one entry per
// physical key/button. No text/composition contents are retained here.
public sealed class PressedRemoteInputs
{
    private readonly List<RemoteInput> _held = [];

    private static bool Same(RemoteInput a, RemoteInput b) => a.Kind == b.Kind &&
        (a.Kind == "button" ? a.Button == b.Button :
            a.ScanCode != 0 && b.ScanCode != 0 ? a.ScanCode == b.ScanCode && a.Extended == b.Extended :
            a.ScanCode == b.ScanCode && a.VirtualKey == b.VirtualKey && a.Extended == b.Extended);

    public int Count => _held.Count;

    public bool IsKeyHeld(int virtualKey)
    {
        for (int i = 0; i < _held.Count; i++)
        {
            var input = _held[i];
            if (input.Kind == "key" && input.VirtualKey == virtualKey) return true;
        }
        return false;
    }

    public void Update(RemoteInput input)
    {
        if (input.Kind == "release") { _held.Clear(); return; }
        if (input.Kind is not ("key" or "button")) return;
        int index = -1;
        for (int i = 0; i < _held.Count; i++)
        {
            if (Same(_held[i], input)) { index = i; break; }
        }
        if (input.Up) { if (index >= 0) _held.RemoveAt(index); }
        else if (index < 0) _held.Add(input with { Repeat = false, RepeatCount = 1 });
    }

    public RemoteInput[] ReleaseButtons()
    {
        var result = _held.Where(input => input.Kind == "button").Reverse().Select(input => input with { Up = true }).ToArray();
        _held.RemoveAll(input => input.Kind == "button");
        return result;
    }

    public RemoteInput[] ReleaseAll()
    {
        if (_held.Count == 0) return [];
        var result = new RemoteInput[_held.Count];
        for (int i = 0; i < _held.Count; i++)
            result[i] = _held[_held.Count - 1 - i] with { Up = true, Repeat = false, RepeatCount = 1 };
        _held.Clear();
        return result;
    }
}
