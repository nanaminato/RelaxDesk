using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Media;

public enum EncoderFallbackReason
{
    None,
    HardwareUnavailable,
    HardwareFailed,
    SoftwareUnavailable,
    HighChromaFailed,
    QualityBudgetExceeded
}

public enum EncoderRateMode { Unknown, ConstantBitrate, ConstantQuality, ConstrainedVariableBitrate }

[Flags]
public enum EncoderPolicyApplied { None = 0, SoftwareOnly = 1, StandardChroma = 2 }

public readonly record struct VideoEncoderStatus(MediaCodec Codec, bool Hardware, string Name, int Width,
    int Height, int VideoGeneration, int FrameRateLimit, int? TargetBitrate, EncoderRateMode RateMode,
    int? GopFrames, EncoderFallbackReason Fallback,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    EncoderPolicyApplied Policy = EncoderPolicyApplied.None,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool GopAdjusted = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool RateControlAdjusted = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? QualityQp = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool QualityBudgetExceeded = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool SoftwarePacingLimited = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool BitratePacingLimited = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int CaptureWidth = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int CaptureHeight = 0);

public static class VideoEncoderStatusProtocol
{
    public const string Kind = "video-encoder-status-v1";
    public const string CaptureSizeCapability = "video-capture-size-v1";
    public const int NameLimit = 120;

    public static bool Valid(Packet packet) =>
        packet.EncoderStatus is { } status &&
        packet == new Packet(Kind, packet.Sequence, EncoderStatus: status) && packet.Sequence > 0 &&
        status.Codec is MediaCodec.Av1 or MediaCodec.Hevc or MediaCodec.H264 or MediaCodec.H264444 or MediaCodec.Hevc444 or MediaCodec.DeflateBgra &&
        (!status.Hardware || MediaProtocol.IsStandardVideo(status.Codec) || status.Codec == MediaCodec.Hevc444) &&
        (status.Codec is not (MediaCodec.Hevc or MediaCodec.Av1) || status.Hardware) &&
        status.Name is { Length: > 0 and <= NameLimit } && !string.IsNullOrWhiteSpace(status.Name) &&
        !status.Name.Any(char.IsControl) &&
        status.Width > 0 && status.Height > 0 && (long)status.Width * status.Height <= 8_294_400 &&
        (status is { CaptureWidth: 0, CaptureHeight: 0 } ||
            status is { CaptureWidth: > 0 and <= 65536, CaptureHeight: > 0 and <= 65536 } &&
            (long)status.CaptureWidth * status.CaptureHeight <= DisplayTopology.MaximumFramePixels) &&
        status.VideoGeneration is >= 1 and <= 1_000_000 && status.FrameRateLimit is >= 5 and <= 144 &&
        (status.TargetBitrate is null ||
            (MediaProtocol.IsStandardVideo(status.Codec) || status.Codec == MediaCodec.Hevc444) &&
            status.TargetBitrate is >= VideoSettingsProtocol.MinimumBitrate and <= VideoSettingsProtocol.MaximumBitrate) &&
        (status.GopFrames is null || status.GopFrames is >= 1 and <= (144 * VideoProfile.MaximumGopSeconds)) &&
        (!(status.GopAdjusted || status.RateControlAdjusted || status.QualityBudgetExceeded) || MediaProtocol.IsStandardVideo(status.Codec)) &&
        (!status.SoftwarePacingLimited || status is { Codec: MediaCodec.H264, Hardware: false }) &&
        (status.QualityQp is null || MediaProtocol.IsStandardVideo(status.Codec) && status is { RateMode: EncoderRateMode.ConstantQuality, QualityQp: >= 1 and <= 51 }) &&
        Enum.IsDefined(status.RateMode) && Enum.IsDefined(status.Fallback) &&
        (status.Policy & ~(EncoderPolicyApplied.SoftwareOnly | EncoderPolicyApplied.StandardChroma)) == 0 &&
        (!status.Policy.HasFlag(EncoderPolicyApplied.SoftwareOnly) || status.Codec == MediaCodec.H264 && !status.Hardware) &&
        (!status.Policy.HasFlag(EncoderPolicyApplied.StandardChroma) || !MediaProtocol.IsHighChromaVideo(status.Codec));

    public static MediaCodec BaseCodec(MediaCodec codec) => codec is MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta
        ? MediaCodec.DeflateBgra : codec;
}
