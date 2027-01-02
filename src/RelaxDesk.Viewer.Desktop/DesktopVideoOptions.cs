using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal static class DesktopVideoOptions
{
    private static readonly VideoExperiencePreset[] Presets =
    [
        VideoExperiencePreset.Office, VideoExperiencePreset.Motion,
        VideoExperiencePreset.LowBandwidth, VideoExperiencePreset.Compatibility
    ];
    private static readonly (int Fps, int Bitrate)[] Manual =
        [(30, 4_000_000), (60, 8_000_000), (60, 16_000_000)];

    internal static string[] Labels() => [
        Strings.Get("Viewer.Preset.Office"), Strings.Get("Viewer.Preset.Motion"),
        Strings.Get("Viewer.Preset.LowBandwidth"), Strings.Get("Viewer.Preset.Compatibility"),
        .. Manual.Select(rate => $"{rate.Fps} FPS · {rate.Bitrate / 1_000_000} Mbps")
    ];

    internal static int Index(ViewerPreferences saved)
    {
        int preset = Array.IndexOf(Presets, saved.ExperiencePreset);
        if (preset >= 0) return preset;
        int manual = Array.IndexOf(Manual, (saved.FramesPerSecond, saved.Bitrate));
        return manual < 0 ? 0 : Presets.Length + manual;
    }

    internal static ViewerPreferences Select(ViewerPreferences current, int index)
    {
        if (index < Presets.Length) return VideoExperiencePresets.Apply(current, Presets[index]);
        var rate = Manual[index - Presets.Length];
        return VideoExperiencePresets.Apply(current, VideoExperiencePreset.Office) with
        {
            ExperiencePreset = VideoExperiencePreset.Custom,
            FramesPerSecond = rate.Fps, Bitrate = rate.Bitrate, AutomaticVideoQuality = false
        };
    }

    internal static VideoSettings Settings(ViewerPreferences options) =>
        new(options.FramesPerSecond, options.Bitrate, 1, options.VideoMaximumHeight);

    internal static VideoProfile Profile(ViewerPreferences options) =>
        new(options.EncoderPreference, options.VideoGopSeconds, options.VideoRateControl,
            options.VideoQualityQp, options.AutoCodecPriority, options.QsvIntraRefresh);
}
