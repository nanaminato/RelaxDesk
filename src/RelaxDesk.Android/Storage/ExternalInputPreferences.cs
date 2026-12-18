using Android.Content;
using RelaxDesk.Mobile.Media.Input;

namespace RelaxDesk.Mobile;

/// <summary>
/// Reads and writes external keyboard, mouse, and scroll preferences in relaxdesk_input_v1.
/// </summary>
internal static class ExternalInputPreferences
{
    const string PrefsName = "relaxdesk_input_v1";
    const string KeyKeyboardPassthrough = "external_keyboard_passthrough";
    const string KeyScrollPrecision = "scroll_precision";
    const string KeyEdgeAutoPan = "edge_auto_pan";
    const string KeyHintMouseShown = "hint_external_mouse_shown";
    const string KeyHintKeyboardShown = "hint_external_keyboard_shown";

    public static bool ReadKeyboardPassthrough(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        return prefs?.GetBoolean(KeyKeyboardPassthrough, true) ?? true;
    }

    public static void WriteKeyboardPassthrough(Context context, bool passthrough)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(KeyKeyboardPassthrough, passthrough);
        editor?.Apply();
    }

    public static ScrollEmissionMode ReadScrollMode(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        bool precision = prefs?.GetBoolean(KeyScrollPrecision, false) ?? false;
        return precision ? ScrollEmissionMode.Precision : ScrollEmissionMode.StandardNotch;
    }

    public static void WriteScrollMode(Context context, ScrollEmissionMode mode)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(KeyScrollPrecision, mode == ScrollEmissionMode.Precision);
        editor?.Apply();
    }

    public static bool ReadEdgeAutoPan(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        return prefs?.GetBoolean(KeyEdgeAutoPan, true) ?? true;
    }

    public static void WriteEdgeAutoPan(Context context, bool enabled)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutBoolean(KeyEdgeAutoPan, enabled);
        editor?.Apply();
    }

    public static bool TryConsumeOneTimeHint(Context context, bool isMouse)
    {
        string key = isMouse ? KeyHintMouseShown : KeyHintKeyboardShown;
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        if (prefs?.GetBoolean(key, false) == true) return false;
        using var editor = prefs?.Edit();
        editor?.PutBoolean(key, true);
        editor?.Apply();
        return true;
    }
}
