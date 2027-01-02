using RelaxDesk.Core.Media;

namespace RelaxDesk.Windows.Connection;

public enum VideoExperiencePreset { Custom, Office, TextClarity, Motion, LowBandwidth, Compatibility }

public static class VideoExperiencePresets
{
    // Legacy profiles may have more than one flag. Resolve them in the
    // same order as the WPF editor before saving a single picture mode.
    public static int PictureMode(ViewerPreferences value) =>
        value.HybridTextRefinement ? 7 : value.Hevc444 ? 6 : value.H264444 ? 5 :
        value.RgbLossless ? 4 : value.CodecPreference switch
        {
            VideoCodecPreference.Av1 => 1,
            VideoCodecPreference.Hevc => 2,
            VideoCodecPreference.H264 => 3,
            _ => 0
        };

    public static (bool Priority, bool Chroma, bool Encoder) PictureFields(int mode, AutoCodecPriority priority) =>
        (mode is 0 or 7,
         mode is 5 or 6 || mode == 0 && priority == AutoCodecPriority.HighChromaFirst,
         mode is not (4 or 5 or 6));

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
            Hevc444 = false,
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
            HybridTextRefinement = preset is VideoExperiencePreset.Office or VideoExperiencePreset.LowBandwidth,
            DecodeMode = decode,
            Gpu = gpu,
            Zoom = 100
        };
    }

    public static ViewerPreferences WithMatchingPreset(ViewerPreferences value)
    {
        if (value.ExperiencePreset == VideoExperiencePreset.Custom) return value;
        var expected = Apply(value, value.ExperiencePreset);
        if (value is { ExperiencePreset: VideoExperiencePreset.Office, Zoom: 0 })
            expected = expected with { Zoom = 0 };
        return expected == value ? value : value with { ExperiencePreset = VideoExperiencePreset.Custom };
    }
}
