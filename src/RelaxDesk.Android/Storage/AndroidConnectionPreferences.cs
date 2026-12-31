using Android.Content;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;

namespace RelaxDesk.Mobile;

internal enum AndroidExperiencePreset
{
    Custom = 0,
    Balanced = 1,
    LowLatency = 2,
    CrispOffice = 3,
    BandwidthSaver = 4,
    Compatibility = 5
}

/// <summary>
/// Unified storage for Android video stream defaults and Host VideoProfile preferences,
/// aligned with desktop ViewerPreferencesStore and shared with in-session video controls.
/// </summary>
internal static class AndroidConnectionPreferences
{
    const string PrefsName = "relaxdesk_video_v1";
    const string KeyFps = "fps";
    const string KeyBitrate = "bitrate";
    const string KeyAutomatic = "automatic";
    const string KeyMaximumHeight = "maximum_height";
    const string KeyAllowResolutionReduction = "allow_resolution_reduction";
    const string KeyForceSdr = "force_sdr";
    const string KeyEncoderPreference = "encoder_preference";
    const string KeyCodecPriority = "codec_priority";
    const string KeyQsv = "qsv_intra_refresh";
    const string KeyRecommendations = "network_recommendations";
    const string KeyGopSeconds = "gop_seconds";
    const string KeyRateControl = "rate_control";
    const string KeyQualityQp = "quality_qp";

    public static readonly int[] FrameRates = [5, 10, 15, 24, 30, 45, 60, 90, 120, 144];
    public static readonly int[] Bitrates = [1_000_000, 2_000_000, 4_000_000, 6_000_000, 8_000_000, 12_000_000, 16_000_000, 20_000_000, 30_000_000, 50_000_000, 100_000_000];
    public static readonly int?[] MaximumHeights = [null, 2160, 1440, 1080, 720];
    public static readonly int[] GopSecondsOptions = VideoProfile.GopChoices;
    public static readonly int[] QualityQpOptions = [0, 18, 22, 26, 30, 34, 38];
    public static readonly AutoCodecPriority[] CodecPriorities =
    [
        AutoCodecPriority.Av1HevcH264,
        AutoCodecPriority.HevcAv1H264,
        AutoCodecPriority.HevcH264,
        AutoCodecPriority.H264Hevc
    ];

    // Independent of the bitrate and codec presets.
    public static bool ReadForceSdr(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        return prefs?.GetBoolean(KeyForceSdr, false) ?? false;
    }

    public static void WriteForceSdr(Context context, bool enabled)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(KeyForceSdr, enabled);
        editor?.Apply();
    }

    public static AndroidVideoPreferences ReadVideoPreferences(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        if (prefs is null) return new();
        try
        {
            int maximumHeight = prefs.GetInt(KeyMaximumHeight, 0);
            return new AndroidVideoPreferences(
                prefs.GetInt(KeyFps, 30),
                prefs.GetInt(KeyBitrate, 8_000_000),
                prefs.GetBoolean(KeyAutomatic, false),
                maximumHeight == 0 ? null : maximumHeight,
                prefs.GetBoolean(KeyAllowResolutionReduction, false)).Validate();
        }
        catch (InvalidDataException)
        {
            return new();
        }
    }

    public static void WriteVideoPreferences(Context context, AndroidVideoPreferences value)
    {
        value.Validate();
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        if (editor is null) return;
        editor.PutInt(KeyFps, value.FramesPerSecond);
        editor.PutInt(KeyBitrate, value.Bitrate);
        editor.PutBoolean(KeyAutomatic, value.Automatic);
        editor.PutInt(KeyMaximumHeight, value.MaximumHeight ?? 0);
        editor.PutBoolean(KeyAllowResolutionReduction, value.AllowResolutionReduction);
        editor.Apply();
    }

    public static bool RecommendationsEnabled(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        return prefs?.GetBoolean(KeyRecommendations, true) ?? true;
    }

    public static void SetRecommendations(Context context, bool enabled)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(KeyRecommendations, enabled);
        editor?.Apply();
    }

    public static VideoProfile ReadVideoProfile(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        if (prefs is null) return new();
        var encoder = (VideoEncoderPreference)prefs.GetInt(KeyEncoderPreference, (int)VideoEncoderPreference.Auto);
        if (!Enum.IsDefined(encoder)) encoder = VideoEncoderPreference.Auto;

        var priority = (AutoCodecPriority)prefs.GetInt(KeyCodecPriority, (int)AutoCodecPriority.Av1HevcH264);
        if (Array.IndexOf(CodecPriorities, priority) < 0) priority = AutoCodecPriority.Av1HevcH264;

        int gop = prefs.GetInt(KeyGopSeconds, VideoProfile.MaximumGopSeconds);
        if (!VideoProfile.ValidGop(gop)) gop = VideoProfile.MaximumGopSeconds;

        var rateControl = (VideoRateControlPreference)prefs.GetInt(KeyRateControl, (int)VideoRateControlPreference.Auto);
        if (!Enum.IsDefined(rateControl)) rateControl = VideoRateControlPreference.Auto;

        int qp = rateControl == VideoRateControlPreference.ConstantQuality ? prefs.GetInt(KeyQualityQp, 0) : 0;
        if (qp is < 0 or > 51) qp = 0;

        var profile = new VideoProfile(encoder, gop, rateControl, qp, priority, prefs.GetBoolean(KeyQsv, true));
        return profile.IsValid ? profile : new();
    }

    public static void WriteVideoProfile(Context context, VideoProfile value)
    {
        var normalized = value.RateControl == VideoRateControlPreference.ConstantQuality
            ? value
            : value with { QualityQp = 0 };
        if (!normalized.IsValid) normalized = new();

        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        if (editor is null) return;
        editor.PutInt(KeyEncoderPreference, (int)normalized.Encoder);
        editor.PutInt(KeyCodecPriority, (int)normalized.CodecPriority);
        editor.PutBoolean(KeyQsv, normalized.QsvIntraRefresh);
        editor.PutInt(KeyGopSeconds, normalized.GopSeconds);
        editor.PutInt(KeyRateControl, (int)normalized.RateControl);
        editor.PutInt(KeyQualityQp, normalized.QualityQp);
        editor.Apply();
    }

    public static void ApplyPreset(Context context, AndroidExperiencePreset preset)
    {
        switch (preset)
        {
            case AndroidExperiencePreset.Balanced:
                OriginalPicturePreference.WriteMode(context, AndroidPictureMode.Auto);
                VideoTransportPreference.Write(context, NetworkMode.Auto);
                WriteVideoPreferences(context, new(60, 12_000_000, Automatic: true, MaximumHeight: null, AllowResolutionReduction: false));
                WriteVideoProfile(context, new(VideoEncoderPreference.Auto, VideoProfile.MaximumGopSeconds, VideoRateControlPreference.Auto, 0, AutoCodecPriority.Av1HevcH264, true));
                break;

            case AndroidExperiencePreset.LowLatency:
                OriginalPicturePreference.WriteMode(context, AndroidPictureMode.Auto);
                VideoTransportPreference.Write(context, NetworkMode.Auto);
                WriteVideoPreferences(context, new(60, 10_000_000, Automatic: true, MaximumHeight: 1080, AllowResolutionReduction: true));
                WriteVideoProfile(context, new(VideoEncoderPreference.HardwarePreferred, VideoProfile.MaximumGopSeconds, VideoRateControlPreference.ConstantBitrate, 0, AutoCodecPriority.H264Hevc, true));
                break;

            case AndroidExperiencePreset.CrispOffice:
                OriginalPicturePreference.WriteMode(context, AndroidPictureMode.Auto);
                VideoTransportPreference.Write(context, NetworkMode.Auto);
                WriteVideoPreferences(context, new(30, 16_000_000, Automatic: false, MaximumHeight: null, AllowResolutionReduction: false));
                WriteVideoProfile(context, new(VideoEncoderPreference.Auto, 0, VideoRateControlPreference.ConstrainedVariableBitrate, 0, AutoCodecPriority.Av1HevcH264));
                break;

            case AndroidExperiencePreset.BandwidthSaver:
                OriginalPicturePreference.WriteMode(context, AndroidPictureMode.Auto);
                VideoTransportPreference.Write(context, NetworkMode.Auto);
                WriteVideoPreferences(context, new(30, 4_000_000, Automatic: true, MaximumHeight: 1080, AllowResolutionReduction: true));
                WriteVideoProfile(context, new(VideoEncoderPreference.Auto, 0, VideoRateControlPreference.ConstrainedVariableBitrate, 0, AutoCodecPriority.Av1HevcH264));
                break;

            case AndroidExperiencePreset.Compatibility:
                OriginalPicturePreference.WriteMode(context, AndroidPictureMode.H264);
                VideoTransportPreference.Write(context, NetworkMode.Tcp);
                WriteVideoPreferences(context, new(30, 8_000_000, Automatic: false, MaximumHeight: null, AllowResolutionReduction: false));
                WriteVideoProfile(context, new(VideoEncoderPreference.Auto, 0, VideoRateControlPreference.Auto, 0, AutoCodecPriority.H264Hevc));
                break;
        }
    }

    public static AndroidExperiencePreset DetectPreset(Context context)
    {
        var picture = OriginalPicturePreference.ReadMode(context);
        var transport = VideoTransportPreference.Read(context);
        var video = ReadVideoPreferences(context);
        var profile = ReadVideoProfile(context);

        if (picture == AndroidPictureMode.Auto && transport == NetworkMode.Auto &&
            video == new AndroidVideoPreferences(60, 12_000_000, true, null, false) &&
            profile == new VideoProfile(VideoEncoderPreference.Auto, VideoProfile.MaximumGopSeconds, VideoRateControlPreference.Auto, 0, AutoCodecPriority.Av1HevcH264, true))
            return AndroidExperiencePreset.Balanced;

        if (picture == AndroidPictureMode.Auto && transport == NetworkMode.Auto &&
            video == new AndroidVideoPreferences(60, 10_000_000, true, 1080, true) &&
            profile == new VideoProfile(VideoEncoderPreference.HardwarePreferred, VideoProfile.MaximumGopSeconds, VideoRateControlPreference.ConstantBitrate, 0, AutoCodecPriority.H264Hevc, true))
            return AndroidExperiencePreset.LowLatency;

        if (picture == AndroidPictureMode.Auto && transport == NetworkMode.Auto &&
            video == new AndroidVideoPreferences(30, 16_000_000, false, null, false) &&
            profile == new VideoProfile(VideoEncoderPreference.Auto, 0, VideoRateControlPreference.ConstrainedVariableBitrate, 0, AutoCodecPriority.Av1HevcH264))
            return AndroidExperiencePreset.CrispOffice;

        if (picture == AndroidPictureMode.Auto && transport == NetworkMode.Auto &&
            video == new AndroidVideoPreferences(30, 4_000_000, true, 1080, true) &&
            profile == new VideoProfile(VideoEncoderPreference.Auto, 0, VideoRateControlPreference.ConstrainedVariableBitrate, 0, AutoCodecPriority.Av1HevcH264))
            return AndroidExperiencePreset.BandwidthSaver;

        if (picture == AndroidPictureMode.H264 && transport == NetworkMode.Tcp &&
            video == new AndroidVideoPreferences(30, 8_000_000, false, null, false) &&
            profile == new VideoProfile(VideoEncoderPreference.Auto, 0, VideoRateControlPreference.Auto, 0, AutoCodecPriority.H264Hevc))
            return AndroidExperiencePreset.Compatibility;

        return AndroidExperiencePreset.Custom;
    }
}
