namespace RelaxDesk.Core;

public enum VideoEncoderPreference
{
    Auto,
    HardwarePreferred,
    SoftwareOnly
}

public sealed record VideoProfile(VideoEncoderPreference Encoder = VideoEncoderPreference.Auto,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    int GopSeconds = 0)
{
    public const int MaximumGopSeconds = 10;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Enum.IsDefined(Encoder) && GopSeconds is >= 0 and <= MaximumGopSeconds;
}
