using Android.Content;

namespace RelaxDesk.Mobile;

internal static class OriginalPicturePreference
{
    const string Preferences = "relaxdesk_video_v1";
    const string Key = "rgb_lossless";

    public static bool Read(Context context)
    {
        using var prefs = context.GetSharedPreferences(Preferences, FileCreationMode.Private);
        return prefs?.GetBoolean(Key, false) ?? false;
    }

    public static void Write(Context context, bool enabled)
    {
        using var prefs = context.GetSharedPreferences(Preferences, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(Key, enabled);
        editor?.Apply();
    }
}
