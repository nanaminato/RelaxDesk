namespace RelaxDesk.Mobile.Media.Input;

public enum InputRoute
{
    Ignore = 0,
    Finger,
    Stylus,
    Mouse,
    MouseRelative,
    TouchpadGesture,
    TouchpadRaw,
    Keyboard,
    SystemNavigation
}

public enum LocalControlAction
{
    None = 0,
    ReleaseCaptureAndShowToolbar,
    SendSecureAttention
}

/// <summary>
/// Stable Android framework integer constants from InputDevice, MotionEvent and KeyEvent
/// so platform-independent classification and unit tests require no Android bindings.
/// </summary>
public static class AndroidInputConstants
{
    // InputDevice.SOURCE_*
    public const int SourceKeyboard = 0x00000101;
    public const int SourceTouchscreen = 0x00001002;
    public const int SourceMouse = 0x00002002;
    public const int SourceStylus = 0x00004002;
    public const int SourceBluetoothStylus = 0x0000C002;
    public const int SourceTouchpad = 0x00100008;
    public const int SourceMouseRelative = 0x00020004;

    // InputDevice.KEYBOARD_TYPE_*
    public const int KeyboardTypeNone = 0;
    public const int KeyboardTypeNonAlphabetic = 1;
    public const int KeyboardTypeAlphabetic = 2;

    // MotionEvent.TOOL_TYPE_*
    public const int ToolTypeUnknown = 0;
    public const int ToolTypeFinger = 1;
    public const int ToolTypeStylus = 2;
    public const int ToolTypeMouse = 3;
    public const int ToolTypeEraser = 4;

    // MotionEvent.CLASSIFICATION_* (API 34+)
    public const int ClassificationNone = 0;
    public const int ClassificationTwoFingerSwipe = 3;
    public const int ClassificationMultiFingerSwipe = 4;
    public const int ClassificationPinch = 5;

    // MotionEvent.BUTTON_*
    public const int ButtonPrimary = 1 << 0;
    public const int ButtonSecondary = 1 << 1;
    public const int ButtonTertiary = 1 << 2;
    public const int ButtonBack = 1 << 3;
    public const int ButtonForward = 1 << 4;

    // KeyEvent.KEYCODE_* (selected constants used in classification & shortcuts)
    public const int KeycodeHome = 3;
    public const int KeycodeBack = 4;
    public const int KeycodeVolumeUp = 24;
    public const int KeycodeVolumeDown = 25;
    public const int KeycodePower = 26;
    public const int KeycodeCamera = 27;
    public const int KeycodeTab = 61;
    public const int KeycodeEnter = 66;
    public const int KeycodeDel = 67;
    public const int KeycodeMenu = 82;
    public const int KeycodeEscape = 111;
    public const int KeycodeForwardDel = 112;
    public const int KeycodeScrollLock = 116;
    public const int KeycodeSysRq = 120;
    public const int KeycodeBreak = 121;
    public const int KeycodeMoveHome = 122;
    public const int KeycodeMoveEnd = 123;
    public const int KeycodeInsert = 124;
    public const int KeycodeForward = 125;
    public const int KeycodeF1 = 131;
    public const int KeycodeF12 = 142;
    public const int KeycodeNumpadEnter = 160;
    public const int KeycodeVolumeMute = 164;
    public const int KeycodeAppSwitch = 187;
    public const int KeycodeAssist = 219;
    public const int KeycodeBrightnessDown = 220;
    public const int KeycodeBrightnessUp = 221;
    public const int KeycodeVoiceAssist = 231;
    public const int KeycodeDpadUp = 19;
    public const int KeycodeDpadDown = 20;
    public const int KeycodeDpadLeft = 21;
    public const int KeycodeDpadRight = 22;
    public const int KeycodePageUp = 92;
    public const int KeycodePageDown = 93;
    public const int KeycodeF13 = 327;
    public const int KeycodeF24 = 338;

    // KeyEvent.META_*
    public const int MetaAltOn = 0x00000002;
    public const int MetaAltLeftOn = 0x00000010;
    public const int MetaAltRightOn = 0x00000020;
    public const int MetaCtrlOn = 0x00001000;
    public const int MetaMetaOn = 0x00010000;
}

public static class InputSourceClassifier
{
    public static bool IsSystemReservedKey(int keycode) => keycode is
        AndroidInputConstants.KeycodeHome or
        AndroidInputConstants.KeycodePower or
        AndroidInputConstants.KeycodeVolumeUp or
        AndroidInputConstants.KeycodeVolumeDown or
        AndroidInputConstants.KeycodeVolumeMute or
        AndroidInputConstants.KeycodeCamera or
        AndroidInputConstants.KeycodeAppSwitch or
        AndroidInputConstants.KeycodeAssist or
        AndroidInputConstants.KeycodeVoiceAssist or
        AndroidInputConstants.KeycodeBrightnessDown or
        AndroidInputConstants.KeycodeBrightnessUp;

    public static InputRoute ClassifyKey(int keycode, int source, int keyboardType, bool isVirtual)
    {
        if (IsSystemReservedKey(keycode))
            return InputRoute.SystemNavigation;

        bool fromMouse = (source & AndroidInputConstants.SourceMouse) == AndroidInputConstants.SourceMouse ||
                         (source & AndroidInputConstants.SourceMouseRelative) == AndroidInputConstants.SourceMouseRelative;
        bool fromKeyboard = (source & AndroidInputConstants.SourceKeyboard) == AndroidInputConstants.SourceKeyboard;

        // Navigation bar / gesture Back does not come from keyboard or mouse
        if (keycode == AndroidInputConstants.KeycodeBack && !fromKeyboard && !fromMouse)
            return InputRoute.SystemNavigation;

        // Mouse side buttons sometimes synthesize KEYCODE_BACK / KEYCODE_FORWARD
        if (keycode is AndroidInputConstants.KeycodeBack or AndroidInputConstants.KeycodeForward && fromMouse && !fromKeyboard)
            return InputRoute.Ignore;

        if (keyboardType == AndroidInputConstants.KeyboardTypeAlphabetic || (fromKeyboard && !isVirtual))
            return InputRoute.Keyboard;

        if (keycode == AndroidInputConstants.KeycodeBack)
            return InputRoute.SystemNavigation;

        return InputRoute.Ignore;
    }

    public static InputRoute ClassifyMotion(int source, int toolType, int classification)
    {
        if (classification is AndroidInputConstants.ClassificationTwoFingerSwipe or AndroidInputConstants.ClassificationPinch)
            return InputRoute.TouchpadGesture;

        if (classification == AndroidInputConstants.ClassificationMultiFingerSwipe)
            return InputRoute.SystemNavigation;

        if ((source & AndroidInputConstants.SourceMouseRelative) == AndroidInputConstants.SourceMouseRelative)
            return InputRoute.MouseRelative;

        if (toolType == AndroidInputConstants.ToolTypeMouse ||
            (source & AndroidInputConstants.SourceMouse) == AndroidInputConstants.SourceMouse)
            return InputRoute.Mouse;

        if ((source & AndroidInputConstants.SourceTouchpad) == AndroidInputConstants.SourceTouchpad)
            return InputRoute.TouchpadRaw;

        if (toolType is AndroidInputConstants.ToolTypeStylus or AndroidInputConstants.ToolTypeEraser)
            return InputRoute.Stylus;

        if (toolType == AndroidInputConstants.ToolTypeFinger &&
            (source & AndroidInputConstants.SourceTouchscreen) == AndroidInputConstants.SourceTouchscreen)
            return InputRoute.Finger;

        return InputRoute.Ignore;
    }

    /// <summary>
    /// Returns true if a physical key should bypass local IME composition in Local IME mode
    /// and be forwarded directly as a scancode key event.
    /// </summary>
    public static bool IsLocalImeBypassKey(int keycode, int metaState, bool imeComposing)
    {
        // Ctrl, Meta, or Left Alt (not AltGr) chords always bypass IME
        bool ctrlOrMeta = (metaState & (AndroidInputConstants.MetaCtrlOn | AndroidInputConstants.MetaMetaOn)) != 0;
        bool leftAltOnly = (metaState & AndroidInputConstants.MetaAltLeftOn) != 0 &&
                           (metaState & AndroidInputConstants.MetaAltRightOn) == 0;
        if (ctrlOrMeta || leftAltOnly)
            return true;

        if (keycode is
            AndroidInputConstants.KeycodeDpadUp or
            AndroidInputConstants.KeycodeDpadDown or
            AndroidInputConstants.KeycodeDpadLeft or
            AndroidInputConstants.KeycodeDpadRight or
            AndroidInputConstants.KeycodeMoveHome or
            AndroidInputConstants.KeycodeMoveEnd or
            AndroidInputConstants.KeycodePageUp or
            AndroidInputConstants.KeycodePageDown or
            AndroidInputConstants.KeycodeInsert or
            AndroidInputConstants.KeycodeForwardDel or
            AndroidInputConstants.KeycodeEscape or
            AndroidInputConstants.KeycodeTab or
            AndroidInputConstants.KeycodeSysRq or
            AndroidInputConstants.KeycodeBreak or
            AndroidInputConstants.KeycodeScrollLock or
            AndroidInputConstants.KeycodeMenu)
            return true;

        if (keycode is >= AndroidInputConstants.KeycodeF1 and <= AndroidInputConstants.KeycodeF12)
            return true;

        if (keycode is >= AndroidInputConstants.KeycodeF13 and <= AndroidInputConstants.KeycodeF24)
            return true;

        if (!imeComposing && keycode is AndroidInputConstants.KeycodeEnter or AndroidInputConstants.KeycodeNumpadEnter or AndroidInputConstants.KeycodeDel)
            return true;

        return false;
    }

    public static LocalControlAction CheckLocalControlChord(int keycode, bool ctrlHeld, bool altHeld)
    {
        if (!ctrlHeld || !altHeld)
            return LocalControlAction.None;

        return keycode switch
        {
            AndroidInputConstants.KeycodeMoveHome => LocalControlAction.ReleaseCaptureAndShowToolbar,
            AndroidInputConstants.KeycodeMoveEnd => LocalControlAction.SendSecureAttention,
            _ => LocalControlAction.None
        };
    }
}
