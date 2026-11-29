using Android.Content;

namespace RelaxDesk.Mobile;

internal static class DiagnosticLogPreference
{
    const string PreferencesName = "relaxdesk_settings_v1";
    const string Key = "diagnostic_logging";
    static volatile bool enabled;

    public static bool Enabled => enabled;

    public static void Load(Context context)
    {
        using var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
        enabled = preferences?.GetBoolean(Key, false) ?? false;
    }

    public static void SetEnabled(Context context, bool value)
    {
        using var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
        using var editor = preferences?.Edit();
        editor?.PutBoolean(Key, value);
        editor?.Apply();
        enabled = value;
    }
}
