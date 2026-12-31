using RelaxDesk.Core.Localization;

namespace RelaxDesk.Core.Media;

[Flags]
public enum VideoPolicyLimits
{
    None = 0,
    FrameRate = 1,
    Bitrate = 2,
    Resolution = 4
}

public sealed record VideoPolicy(int? MaximumFramesPerSecond = null, int? MaximumBitrate = null,
    int? MaximumHeight = null, bool ForceSoftwareEncoder = false, bool AllowH264444 = true, bool AllowRgbLossless = true)
{
    public VideoPolicy Validate()
    {
        VideoSettingsProtocol.Validate(new(MaximumFramesPerSecond ?? VideoSettingsProtocol.Default.FramesPerSecond,
            MaximumBitrate ?? VideoSettingsProtocol.Default.Bitrate, 1, MaximumHeight));
        return this;
    }

    public (VideoSettings Settings, VideoPolicyLimits Limits) Apply(VideoSettings requested)
    {
        int fps = Math.Min(requested.FramesPerSecond, MaximumFramesPerSecond ?? int.MaxValue);
        int bitrate = Math.Min(requested.Bitrate, MaximumBitrate ?? int.MaxValue);
        int? height = MaximumHeight is int cap ? Math.Min(requested.MaximumHeight ?? cap, cap) : requested.MaximumHeight;
        var limits = VideoPolicyLimits.None;
        if (fps != requested.FramesPerSecond) limits |= VideoPolicyLimits.FrameRate;
        if (bitrate != requested.Bitrate) limits |= VideoPolicyLimits.Bitrate;
        if (height != requested.MaximumHeight) limits |= VideoPolicyLimits.Resolution;
        return (requested with { FramesPerSecond = fps, Bitrate = bitrate, MaximumHeight = height }, limits);
    }

    public static bool ValidLimits(VideoPolicyLimits limits, VideoSettings? settings) =>
        (limits & ~(VideoPolicyLimits.FrameRate | VideoPolicyLimits.Bitrate | VideoPolicyLimits.Resolution)) == 0 &&
        (limits == VideoPolicyLimits.None || settings is not null) &&
        (!limits.HasFlag(VideoPolicyLimits.Resolution) || settings?.MaximumHeight is not null);

    public static bool ValidGrant(VideoSettings requested, VideoSettings granted, VideoPolicyLimits limits, bool scaling)
    {
        int? requestedHeight = scaling ? requested.MaximumHeight : null;
        if (requested.Refresh != granted.Refresh || !scaling && granted.MaximumHeight is not null ||
            granted.FramesPerSecond > requested.FramesPerSecond || granted.Bitrate > requested.Bitrate ||
            requestedHeight is int cap && (granted.MaximumHeight is null || granted.MaximumHeight > cap))
            return false;

        var expected = VideoPolicyLimits.None;
        if (granted.FramesPerSecond < requested.FramesPerSecond) expected |= VideoPolicyLimits.FrameRate;
        if (granted.Bitrate < requested.Bitrate) expected |= VideoPolicyLimits.Bitrate;
        if (granted.MaximumHeight != requestedHeight) expected |= VideoPolicyLimits.Resolution;
        return limits == expected;
    }

    public static string? DescribeLimits(VideoSettings? settings, VideoPolicyLimits limits)
    {
        if (limits == VideoPolicyLimits.None || settings is null) return null;
        var values = new List<string>(3);
        if (limits.HasFlag(VideoPolicyLimits.FrameRate)) values.Add($"{settings.FramesPerSecond} FPS");
        if (limits.HasFlag(VideoPolicyLimits.Bitrate)) values.Add($"{settings.Bitrate / 1_000_000d:0.##} Mbps");
        if (limits.HasFlag(VideoPolicyLimits.Resolution)) values.Add($"{settings.MaximumHeight}p");
        return Strings.Format("Viewer.HostVideoLimits", string.Join(" · ", values));
    }
}
