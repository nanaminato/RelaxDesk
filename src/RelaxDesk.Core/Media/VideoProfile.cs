namespace RelaxDesk.Core;

public enum VideoEncoderPreference
{
    Auto,
    HardwarePreferred,
    SoftwareOnly
}

public sealed record VideoProfile(VideoEncoderPreference Encoder = VideoEncoderPreference.Auto)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Enum.IsDefined(Encoder);
}
