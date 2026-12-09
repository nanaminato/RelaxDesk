using System.Security.Cryptography;
using System.Text;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Clipboard;

public sealed record ClipboardTextUpdate(string Origin, long Revision, string Text)
{
    public override string ToString() => $"ClipboardTextUpdate revision={Revision} (content redacted)";
}

public static class ClipboardTextProtocol
{
    // Clipboard text has no user-facing byte cap. The bound only keeps the
    // UTF-8 payload addressable as a single int-sized transport field.
    public const int MaximumBytes = int.MaxValue - 32 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public static bool ValidText(string? text)
    {
        if (text is null || text.Contains('\0')) return false;
        try { return StrictUtf8.GetByteCount(text) <= MaximumBytes; }
        catch (EncoderFallbackException) { return false; }
        catch (OverflowException) { return false; }
    }
    public static bool IsValid(Packet packet) => packet.Kind == "clipboard-text-v2" && packet.Sequence > 0 && packet.Revision > 0 &&
        packet.Origin is { Length: 32 } && Guid.TryParseExact(packet.Origin, "N", out var origin) && packet.Origin == origin.ToString("N") &&
        ValidText(packet.Text) && packet.Data is null && packet.Features is null && packet.Capabilities is null && packet.DataTicket is null && !packet.FileResume && packet.FileScope is null &&
        VideoSettingsProtocol.Empty(packet)&&DisplayProtocol.Empty(packet)&&PointerProtocol.Empty(packet)&&packet.ClipboardPull is null&&packet.ClipboardRecovery is null&&packet.ClipboardTicket is null&&packet.AudioTicket is null&&packet.Input is null&&packet.InputVersion==0&&packet.Code == 0 && !packet.Up && packet.X == 0 && packet.Y == 0 && packet.Width == 0 && packet.Height == 0 && packet.CaptureMs == 0 && packet.EncodeMs == 0;
    public static ClipboardTextUpdate Decode(Packet packet) => IsValid(packet)
        ? new(packet.Origin!, packet.Revision, packet.Text!) : throw new InvalidDataException("Invalid text clipboard update");
    public static Packet Encode(ClipboardTextUpdate update, long sequence)
    {
        var packet = new Packet("clipboard-text-v2", sequence, Text: update.Text, Origin: update.Origin, Revision: update.Revision);
        if (!IsValid(packet)) throw new InvalidDataException("Invalid text clipboard update");
        return packet;
    }
    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(StrictUtf8.GetBytes(text)));
}

// Session-only Lamport ordering: simultaneous updates converge using origin as
// tie breaker. Applying remote content never emits a new local update.
public sealed class ClipboardSyncState
{
    public string Origin { get; } = Guid.NewGuid().ToString("N");
    private long _clock, _revision;
    private string _lastOrigin = "", _digest = "";
    public void Baseline(string text)
    {
        if (!ClipboardTextProtocol.ValidText(text)) throw new InvalidDataException("Unsupported clipboard text");
        _digest = ClipboardTextProtocol.Digest(text);
    }
    public ClipboardTextUpdate? ObserveLocal(string text)
    {
        if (!ClipboardTextProtocol.ValidText(text)) return null;
        string next = ClipboardTextProtocol.Digest(text);
        if (next == _digest) return null;
        _digest = next; _revision = _clock = checked(_clock + 1); _lastOrigin = Origin;
        return new(Origin, _revision, text);
    }
    public bool ShouldApply(ClipboardTextUpdate update)
    {
        _ = ClipboardTextProtocol.Encode(update, 1);
        _clock = Math.Max(_clock, update.Revision);
        return update.Origin != Origin && (update.Revision > _revision ||
            update.Revision == _revision && string.CompareOrdinal(update.Origin, _lastOrigin) > 0);
    }
    public void Applied(ClipboardTextUpdate update)
    {
        if (!ShouldApply(update)) return;
        _revision = update.Revision; _lastOrigin = update.Origin; _digest = ClipboardTextProtocol.Digest(update.Text);
    }
}
