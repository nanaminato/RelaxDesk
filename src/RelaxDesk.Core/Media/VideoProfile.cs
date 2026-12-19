namespace RelaxDesk.Core.Media;

public enum VideoEncoderPreference
{
    Auto,
    HardwarePreferred,
    SoftwareOnly
}

public enum VideoRateControlPreference { Auto, ConstantBitrate, ConstrainedVariableBitrate, ConstantQuality }

public enum ChromaBackendPreference
{
    InProcess,
    FfmpegSubprocess
}

public enum AutoCodecPriority
{
    Av1HevcH264,
    HevcAv1H264,
    HevcH264,
    H264Hevc,
    HighChromaFirst
}

public sealed record VideoProfile(VideoEncoderPreference Encoder = VideoEncoderPreference.Auto,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int GopSeconds = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    VideoRateControlPreference RateControl = VideoRateControlPreference.Auto,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int QualityQp = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    AutoCodecPriority CodecPriority = AutoCodecPriority.Av1HevcH264)
{
    public const int MaximumGopSeconds = 10;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Enum.IsDefined(Encoder) && GopSeconds is >= 0 and <= MaximumGopSeconds && Enum.IsDefined(RateControl) &&
        QualityQp is >= 0 and <= 51 && (QualityQp == 0 || RateControl == VideoRateControlPreference.ConstantQuality) &&
        Enum.IsDefined(CodecPriority);
}
