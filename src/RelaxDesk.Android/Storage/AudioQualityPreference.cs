using Android.Content;
using RelaxDesk.Core.Audio;

namespace RelaxDesk.Mobile;

internal static class AudioQualityPreference
{
    const string Preferences = "relaxdesk_settings_v1";
    const string Key = "system_audio_quality";

    public static SystemAudioQuality Read(Context context)
    {
        using var prefs = context.GetSharedPreferences(Preferences, FileCreationMode.Private);
        var quality = (SystemAudioQuality)(prefs?.GetInt(Key, 0) ?? 0);
        return Enum.IsDefined(quality) ? quality : SystemAudioQuality.Automatic;
    }

    public static void Write(Context context, SystemAudioQuality quality)
    {
        using var prefs = context.GetSharedPreferences(Preferences, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutInt(Key, (int)quality);
        editor?.Apply();
    }
}
