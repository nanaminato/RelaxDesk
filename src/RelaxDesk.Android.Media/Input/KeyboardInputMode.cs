namespace RelaxDesk.Mobile.Media.Input;

/// <summary>
/// Controls how Android soft keyboard, extended keyboard, and external keyboard events
/// are translated into RelaxDesk input-v2 scancode and Unicode packets.
/// </summary>
public enum KeyboardInputMode
{
    /// <summary>
    /// Automatic mode (default): uses scancodes for real physical key events and
    /// shortcut chords (Ctrl/Alt/Win + mappable soft-keyboard key), while keeping
    /// ordinary soft-keyboard text and IME composition as Unicode.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Scancode-preferred mode: prefers physical scancode key events for external
    /// keyboards and single mappable soft-keyboard characters, falling back to
    /// Unicode for multi-character, CJK, emoji, or layout-sensitive symbols when
    /// no shortcut modifier is active.
    /// </summary>
    ScancodePreferred = 1,

    /// <summary>
    /// Text-input mode: prefers Unicode text transmission for multilingual IMEs
    /// and candidate composition while still emitting physical key events for
    /// extended function keys, shortcut chords, and non-text external keys.
    /// </summary>
    TextInput = 2
}
