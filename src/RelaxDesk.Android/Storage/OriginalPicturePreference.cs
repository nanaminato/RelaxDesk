using Android.Content;

namespace RelaxDesk.Mobile;

internal enum AndroidPictureMode
{
    Auto = 0,
    Av1 = 1,
    Hevc = 2,
    H264 = 3,
    RgbLossless = 4
}

internal static class OriginalPicturePreference
{
    const string Preferences = "relaxdesk_video_v1";
    const string LegacyKey = "rgb_lossless";
    const string ModeKey = "picture_mode";

    public static bool Read(Context context) => ReadMode(context) == AndroidPictureMode.RgbLossless;

    public static AndroidPictureMode ReadMode(Context context)
    {
        using var prefs = context.GetSharedPreferences(Preferences, FileCreationMode.Private);
        if (prefs is null) return AndroidPictureMode.Auto;
        if (prefs.Contains(ModeKey))
        {
            int raw = prefs.GetInt(ModeKey, 0);
            if (raw is >= (int)AndroidPictureMode.Auto and <= (int)AndroidPictureMode.RgbLossless)
                return (AndroidPictureMode)raw;
        }
        return prefs.GetBoolean(LegacyKey, false) ? AndroidPictureMode.RgbLossless : AndroidPictureMode.Auto;
    }

    public static void Write(Context context, bool enabled) =>
        WriteMode(context, enabled ? AndroidPictureMode.RgbLossless : AndroidPictureMode.Auto);

    public static void WriteMode(Context context, AndroidPictureMode mode)
    {
        using var prefs = context.GetSharedPreferences(Preferences, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutInt(ModeKey, (int)mode);
        editor?.PutBoolean(LegacyKey, mode == AndroidPictureMode.RgbLossless);
        editor?.Apply();
    }
}
