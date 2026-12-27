namespace RelaxDesk.Core.Audio;

public enum SystemAudioQuality
{
    Automatic,
    DataSaver,
    Standard,
    High,
    Lossless
}

public static class SystemAudioFormat
{
    public const string AutomaticOffer = "audio-opus-stereo-20ms-v1-auto";

    public const int FrameSamples = 960;
    public const int PcmBytes = FrameSamples * AudioProtocol.FrameBytes;
    public const int MaximumOpusBytes = 1275;
    // Runtime encoder targets can fall below the lowest fixed quality offer.
    public const int MinimumOpusBitrate = 32_000;
    public const int MaximumOpusBitrate = 256_000;
    public const int MaximumOpusLossPercent = 30;

    public static int InitialBitrate(SystemAudioQuality quality) => quality switch
    {
        SystemAudioQuality.DataSaver => 64_000,
        SystemAudioQuality.Automatic or SystemAudioQuality.Standard => 128_000,
        SystemAudioQuality.High => MaximumOpusBitrate,
        SystemAudioQuality.Lossless => 0,
        _ => throw new ArgumentOutOfRangeException(nameof(quality))
    };

    public static string? Offer(SystemAudioQuality quality) => quality == SystemAudioQuality.Automatic
        ? AutomaticOffer : InitialBitrate(quality) switch
    {
        0 => null,
        64_000 => "audio-opus-stereo-20ms-v1-64",
        128_000 => "audio-opus-stereo-20ms-v1-128",
        256_000 => "audio-opus-stereo-20ms-v1-256",
        _ => throw new InvalidOperationException()
    };

    internal static bool IsOpusOffer(string value) => ParseBitrate(value) != 0;

    public static int ParseBitrate(string? value) => value switch
    {
        "audio-opus-stereo-20ms-v1-64" => 64_000,
        AutomaticOffer or "audio-opus-stereo-20ms-v1-128" => 128_000,
        "audio-opus-stereo-20ms-v1-256" => 256_000,
        _ => 0
    };
}

public sealed record AudioSendQueueStatistics(int Packets, long Dropped)
{
    public const int Capacity = 2;
    public bool IsValid => Packets is >= 0 and <= Capacity && Dropped >= 0;
}
