namespace RelaxDesk.Core;

public enum EncoderFallbackReason
{
    None,
    HardwareUnavailable,
    HardwareFailed,
    SoftwareUnavailable,
    HighChromaFailed
}

public enum EncoderRateMode { Unknown, ConstantBitrate, ConstantQuality }

public readonly record struct VideoEncoderStatus(MediaCodec Codec, bool Hardware, string Name, int Width,
    int Height, int VideoGeneration, int FrameRateLimit, int? TargetBitrate, EncoderRateMode RateMode,
    int? GopFrames, EncoderFallbackReason Fallback);

public static class VideoEncoderStatusProtocol
{
    public const string Kind = "video-encoder-status-v1";
    public const int NameLimit = 120;

    public static bool Valid(Packet packet) =>
        packet.EncoderStatus is { } status &&
        packet == new Packet(Kind, packet.Sequence, EncoderStatus: status) && packet.Sequence > 0 &&
        status.Codec is MediaCodec.H264 or MediaCodec.H264444 or MediaCodec.DeflateBgra &&
        (!status.Hardware || status.Codec == MediaCodec.H264) &&
        status.Name is { Length: > 0 and <= NameLimit } && !string.IsNullOrWhiteSpace(status.Name) &&
        !status.Name.Any(char.IsControl) &&
        status.Width > 0 && status.Height > 0 && (long)status.Width * status.Height <= 8_294_400 &&
        status.VideoGeneration is >= 1 and <= 1_000_000 && status.FrameRateLimit is >= 5 and <= 144 &&
        (status.TargetBitrate is null ||
            status.Codec == MediaCodec.H264 && status.TargetBitrate is >= VideoSettingsProtocol.MinimumBitrate and <= VideoSettingsProtocol.MaximumBitrate) &&
        (status.GopFrames is null || status.GopFrames is >= 1 and <= 300) &&
        Enum.IsDefined(status.RateMode) && Enum.IsDefined(status.Fallback);

    public static MediaCodec BaseCodec(MediaCodec codec) => codec is MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta
        ? MediaCodec.DeflateBgra : codec;
}
