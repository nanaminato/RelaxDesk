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
    const string KeyKeyboardInputMode = "keyboard_input_mode";
    const string KeyScrollPrecision = "scroll_precision";
    const string KeyEdgeAutoPan = "edge_auto_pan";
    const string KeyHintMouseShown = "hint_external_mouse_shown";
    const string KeyHintKeyboardShown = "hint_external_keyboard_shown";

    public static KeyboardInputMode ReadKeyboardInputMode(Context context, Guid deviceId)
    {
        if (deviceId == Guid.Empty) return ReadKeyboardInputMode(context);
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        string deviceKey = KeyKeyboardInputMode + "_" + deviceId.ToString("N");
        if (prefs is not null && prefs.Contains(deviceKey))
        {
            int raw = prefs.GetInt(deviceKey, (int)KeyboardInputMode.Auto);
            return raw is >= (int)KeyboardInputMode.Auto and <= (int)KeyboardInputMode.TextInput
                ? (KeyboardInputMode)raw
                : KeyboardInputMode.Auto;
        }
        return ReadKeyboardInputMode(context);
    }

    public static void WriteKeyboardInputMode(Context context, Guid deviceId, KeyboardInputMode mode)
    {
        if (deviceId == Guid.Empty)
        {
            WriteKeyboardInputMode(context, mode);
            return;
        }
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutInt(KeyKeyboardInputMode + "_" + deviceId.ToString("N"), (int)mode);
        editor?.Apply();
    }

    public static KeyboardInputMode ReadKeyboardInputMode(Context context)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        if (prefs is null) return KeyboardInputMode.Auto;
        if (prefs.Contains(KeyKeyboardInputMode))
        {
            int raw = prefs.GetInt(KeyKeyboardInputMode, (int)KeyboardInputMode.Auto);
            return raw is >= (int)KeyboardInputMode.Auto and <= (int)KeyboardInputMode.TextInput
                ? (KeyboardInputMode)raw
                : KeyboardInputMode.Auto;
        }
        // Migrate legacy external keyboard preference: explicit Local IME -> TextInput, otherwise Auto.
        bool legacyPassthrough = prefs.GetBoolean(KeyKeyboardPassthrough, true);
        return legacyPassthrough ? KeyboardInputMode.Auto : KeyboardInputMode.TextInput;
    }

    public static void WriteKeyboardInputMode(Context context, KeyboardInputMode mode)
    {
        using var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
        using var editor = prefs?.Edit();
        editor?.PutInt(KeyKeyboardInputMode, (int)mode);
        editor?.PutBoolean(KeyKeyboardPassthrough, mode != KeyboardInputMode.TextInput);
        editor?.Apply();
    }

    public static bool ReadKeyboardPassthrough(Context context) =>
        ReadKeyboardInputMode(context) != KeyboardInputMode.TextInput;

    public static void WriteKeyboardPassthrough(Context context, bool passthrough) =>
        WriteKeyboardInputMode(context, passthrough ? KeyboardInputMode.Auto : KeyboardInputMode.TextInput);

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
