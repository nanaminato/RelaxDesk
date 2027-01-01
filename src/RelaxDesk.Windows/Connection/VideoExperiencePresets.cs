using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Connection;

public enum VideoExperiencePreset { Custom, Office, TextClarity, Motion, LowBandwidth, Compatibility }

public static class VideoExperiencePresets
{
    public static ViewerPreferences Apply(ViewerPreferences current, VideoExperiencePreset preset)
    {
        if (preset == VideoExperiencePreset.Custom) return current with { ExperiencePreset = preset };
        var (fps, bitrate, height, automatic, chroma444, encoder, decode, gpu) = preset switch
        {
            VideoExperiencePreset.Office => (30, 8_000_000, (int?)null, true, false, VideoEncoderPreference.Auto, VideoDecodeMode.Auto, true),
            VideoExperiencePreset.TextClarity => (30, 16_000_000, (int?)null, false, true, VideoEncoderPreference.Auto, VideoDecodeMode.Auto, true),
            VideoExperiencePreset.Motion => (60, 30_000_000, (int?)null, false, false, VideoEncoderPreference.HardwarePreferred, VideoDecodeMode.Auto, true),
            VideoExperiencePreset.LowBandwidth => (15, 2_000_000, (int?)720, true, false, VideoEncoderPreference.Auto, VideoDecodeMode.Auto, true),
            VideoExperiencePreset.Compatibility => (30, 6_000_000, (int?)1080, false, false, VideoEncoderPreference.SoftwareOnly, VideoDecodeMode.Software, false),
            _ => throw new ArgumentOutOfRangeException(nameof(preset))
        };
        return current with
        {
            ExperiencePreset = preset,
            FramesPerSecond = fps,
            Bitrate = bitrate,
            VideoMaximumHeight = height,
            AutomaticVideoQuality = automatic,
            CodecPreference = VideoCodecPreference.Auto,
            RgbLossless = false,
            H264444 = chroma444,
            EncoderPreference = encoder,
            VideoGopSeconds = preset == VideoExperiencePreset.Compatibility
                ? 0 : VideoProfile.MaximumGopSeconds,
            QsvIntraRefresh = preset != VideoExperiencePreset.Compatibility,
            VideoQualityQp = 0,
            VideoRateControl = preset switch
            {
                VideoExperiencePreset.Compatibility => VideoRateControlPreference.ConstantBitrate,
                _ => VideoRateControlPreference.Auto
            },
            AdaptiveVideoReorder = preset != VideoExperiencePreset.Compatibility,
            PredictionParityBudgetPercent = preset == VideoExperiencePreset.Compatibility ? 0 : 6,
            HybridTextRefinement = preset is not (VideoExperiencePreset.Motion or VideoExperiencePreset.Compatibility),
            DecodeMode = decode,
            Gpu = gpu,
            Zoom = 100
        };
    }

    public static ViewerPreferences WithMatchingPreset(ViewerPreferences value) =>
        value.ExperiencePreset == VideoExperiencePreset.Custom || Apply(value, value.ExperiencePreset) == value
            ? value : value with { ExperiencePreset = VideoExperiencePreset.Custom };
}
