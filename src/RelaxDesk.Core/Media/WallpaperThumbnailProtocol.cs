using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Media;

public enum ThumbnailSourceMode
{
    Wallpaper = 0,
    Automatic = 1,
    Manual = 2,
    Off = 3
}

public static class WallpaperThumbnailProtocol
{
    public const string Capability = "wallpaper-thumbnail-v1";
    public const string RequestKind = "wallpaper-thumbnail-request-v1";
    public const string ResponseKind = "wallpaper-thumbnail-v1";
    public const int MaxWidth = 480;
    public const int MaxHeight = 270;
    public const int MaxBytes = 128 * 1024;

    public static Packet Request(long sequence, string? knownSha256 = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sequence, 0);
        if (knownSha256 is not null && !IsValidSha256(knownSha256))
            throw new ArgumentException("Invalid SHA-256 hex digest", nameof(knownSha256));
        return new(RequestKind, Sequence: sequence, Text: knownSha256);
    }

    public static Packet Response(long sequence, int width, int height, byte[]? jpegData, string? sha256)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sequence, 0);
        if (jpegData is null)
            return new(ResponseKind, Sequence: sequence, Text: sha256);
        return new(ResponseKind, Sequence: sequence, Width: width, Height: height, Data: jpegData, Text: sha256);
    }

    public static bool ValidRequest(Packet packet) =>
        packet.Kind == RequestKind &&
        packet.Sequence > 0 &&
        packet.Width == 0 &&
        packet.Height == 0 &&
        packet.Data is null &&
        (packet.Text is null || IsValidSha256(packet.Text));

    public static bool ValidResponse(Packet packet)
    {
        if (packet.Kind != ResponseKind || packet.Sequence <= 0) return false;
        if (packet.Data is null)
            return packet.Width == 0 && packet.Height == 0 && (packet.Text is null || IsValidSha256(packet.Text));
        return packet.Data.Length is >= 4 and <= MaxBytes &&
            packet.Data[0] == 0xFF && packet.Data[1] == 0xD8 &&
            packet.Width is >= 1 and <= MaxWidth &&
            packet.Height is >= 1 and <= MaxHeight &&
            IsValidSha256(packet.Text);
    }

    public static bool IsValidSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
                return false;
        }
        return true;
    }
}
