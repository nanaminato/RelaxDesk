namespace RelaxDesk.Mobile.Media.Input;

public readonly record struct KeyMapping(int VirtualKey, int ScanCode, bool Extended);

/// <summary>
/// Maps Linux evdev scan codes (Android KeyEvent.ScanCode) and Android Keycodes
/// to Windows (VirtualKey, Set-1 ScanCode, Extended) tuples compatible with RelaxDesk input-v2.
/// Prefers explicit evdev scancodes so host keyboard layout and NumLock state work like MSTSC.
/// </summary>
public static class AndroidKeyTable
{
    private static readonly Dictionary<int, KeyMapping> EvdevMap = new()
    {
        // Row 0: Esc, Function keys
        [1] = new(0x1B, 0x01, false),   // Esc
        [59] = new(0x70, 0x3B, false),  // F1
        [60] = new(0x71, 0x3C, false),  // F2
        [61] = new(0x72, 0x3D, false),  // F3
        [62] = new(0x73, 0x3E, false),  // F4
        [63] = new(0x74, 0x3F, false),  // F5
        [64] = new(0x75, 0x40, false),  // F6
        [65] = new(0x76, 0x41, false),  // F7
        [66] = new(0x77, 0x42, false),  // F8
        [67] = new(0x78, 0x43, false),  // F9
        [68] = new(0x79, 0x44, false),  // F10
        [87] = new(0x7A, 0x57, false),  // F11
        [88] = new(0x7B, 0x58, false),  // F12
        [183] = new(0x7C, 0x64, false), // F13
        [184] = new(0x7D, 0x65, false), // F14
        [185] = new(0x7E, 0x66, false), // F15
        [186] = new(0x7F, 0x67, false), // F16
        [187] = new(0x80, 0x68, false), // F17
        [188] = new(0x81, 0x69, false), // F18
        [189] = new(0x82, 0x6A, false), // F19
        [190] = new(0x83, 0x6B, false), // F20
        [191] = new(0x84, 0x6C, false), // F21
        [192] = new(0x85, 0x6D, false), // F22
        [193] = new(0x86, 0x6E, false), // F23
        [194] = new(0x87, 0x76, false), // F24

        // Row 1: Number row
        [41] = new(0xC0, 0x29, false),  // Grave `~
        [2] = new(0x31, 0x02, false),   // 1
        [3] = new(0x32, 0x03, false),   // 2
        [4] = new(0x33, 0x04, false),   // 3
        [5] = new(0x34, 0x05, false),   // 4
        [6] = new(0x35, 0x06, false),   // 5
        [7] = new(0x36, 0x07, false),   // 6
        [8] = new(0x37, 0x08, false),   // 7
        [9] = new(0x38, 0x09, false),   // 8
        [10] = new(0x39, 0x0A, false),  // 9
        [11] = new(0x30, 0x0B, false),  // 0
        [12] = new(0xBD, 0x0C, false),  // Minus
        [13] = new(0xBB, 0x0D, false),  // Equals
        [14] = new(0x08, 0x0E, false),  // Backspace

        // Row 2: QWERTY
        [15] = new(0x09, 0x0F, false),  // Tab
        [16] = new(0x51, 0x10, false),  // Q
        [17] = new(0x57, 0x11, false),  // W
        [18] = new(0x45, 0x12, false),  // E
        [19] = new(0x52, 0x13, false),  // R
        [20] = new(0x54, 0x14, false),  // T
        [21] = new(0x59, 0x15, false),  // Y
        [22] = new(0x55, 0x16, false),  // U
        [23] = new(0x49, 0x17, false),  // I
        [24] = new(0x4F, 0x18, false),  // O
        [25] = new(0x50, 0x19, false),  // P
        [26] = new(0xDB, 0x1A, false),  // LeftBracket
        [27] = new(0xDD, 0x1B, false),  // RightBracket
        [43] = new(0xDC, 0x2B, false),  // Backslash

        // Row 3: ASDF
        [58] = new(0x14, 0x3A, false),  // CapsLock
        [30] = new(0x41, 0x1E, false),  // A
        [31] = new(0x53, 0x1F, false),  // S
        [32] = new(0x44, 0x20, false),  // D
        [33] = new(0x46, 0x21, false),  // F
        [34] = new(0x47, 0x22, false),  // G
        [35] = new(0x48, 0x23, false),  // H
        [36] = new(0x4A, 0x24, false),  // J
        [37] = new(0x4B, 0x25, false),  // K
        [38] = new(0x4C, 0x26, false),  // L
        [39] = new(0xBA, 0x27, false),  // Semicolon
        [40] = new(0xDE, 0x28, false),  // Apostrophe
        [28] = new(0x0D, 0x1C, false),  // Enter

        // Row 4: ZXCV
        [42] = new(0xA0, 0x2A, false),  // Left Shift
        [86] = new(0xE2, 0x56, false),  // ISO 102nd (<>)
        [44] = new(0x5A, 0x2C, false),  // Z
        [45] = new(0x58, 0x2D, false),  // X
        [46] = new(0x43, 0x2E, false),  // C
        [47] = new(0x56, 0x2F, false),  // V
        [48] = new(0x42, 0x30, false),  // B
        [49] = new(0x4E, 0x31, false),  // N
        [50] = new(0x4D, 0x32, false),  // M
        [51] = new(0xBC, 0x33, false),  // Comma
        [52] = new(0xBE, 0x34, false),  // Period
        [53] = new(0xBF, 0x35, false),  // Slash
        [54] = new(0xA1, 0x36, false),  // Right Shift (non-extended!)

        // Row 5: Modifiers & Space
        [29] = new(0xA2, 0x1D, false),  // Left Ctrl
        [125] = new(0x5B, 0x5B, true),  // Left Meta
        [56] = new(0xA4, 0x38, false),  // Left Alt
        [57] = new(0x20, 0x39, false),  // Space
        [100] = new(0xA5, 0x38, true),  // Right Alt / AltGr
        [126] = new(0x5C, 0x5C, true),  // Right Meta
        [127] = new(0x5D, 0x5D, true),  // Menu / Apps
        [97] = new(0xA3, 0x1D, true),   // Right Ctrl

        // System / Editing / Navigation
        [99] = new(0x2C, 0x37, true),   // PrintScreen (SysRq)
        [70] = new(0x91, 0x46, false),  // ScrollLock
        [119] = new(0x13, 0x00, false), // Pause/Break (ScanCode=0 per Host contract)
        [110] = new(0x2D, 0x52, true),  // Insert
        [102] = new(0x24, 0x47, true),  // Home
        [104] = new(0x21, 0x49, true),  // PageUp
        [111] = new(0x2E, 0x53, true),  // Delete
        [107] = new(0x23, 0x4F, true),  // End
        [109] = new(0x22, 0x51, true),  // PageDown
        [103] = new(0x26, 0x48, true),  // Up
        [105] = new(0x25, 0x4B, true),  // Left
        [108] = new(0x28, 0x50, true),  // Down
        [106] = new(0x27, 0x4D, true),  // Right

        // Numpad
        [69] = new(0x90, 0x45, false),  // NumLock
        [98] = new(0x6F, 0x35, true),   // Numpad /
        [55] = new(0x6A, 0x37, false),  // Numpad *
        [74] = new(0x6D, 0x4A, false),  // Numpad -
        [71] = new(0x67, 0x47, false),  // Numpad 7
        [72] = new(0x68, 0x48, false),  // Numpad 8
        [73] = new(0x69, 0x49, false),  // Numpad 9
        [78] = new(0x6B, 0x4E, false),  // Numpad +
        [75] = new(0x64, 0x4B, false),  // Numpad 4
        [76] = new(0x65, 0x4C, false),  // Numpad 5
        [77] = new(0x66, 0x4D, false),  // Numpad 6
        [79] = new(0x61, 0x4F, false),  // Numpad 1
        [80] = new(0x62, 0x50, false),  // Numpad 2
        [81] = new(0x63, 0x51, false),  // Numpad 3
        [96] = new(0x0D, 0x1C, true),   // Numpad Enter
        [82] = new(0x60, 0x52, false),  // Numpad 0
        [83] = new(0x6E, 0x53, false),  // Numpad .

        // JIS / Korean
        [85] = new(0xF3, 0x29, false),  // Zenkaku/Hankaku
        [89] = new(0xC1, 0x73, false),  // JIS Ro
        [92] = new(0x1C, 0x79, false),  // JIS Henkan
        [93] = new(0x15, 0x70, false),  // JIS Katakana/Hiragana
        [94] = new(0x1D, 0x7B, false),  // JIS Muhenkan
        [124] = new(0xDC, 0x7D, false), // JIS Yen
        [122] = new(0x15, 0xF2, false), // Korean Hangul
        [123] = new(0x19, 0xF1, false), // Korean Hanja
    };

    // Fallback table keyed by Android KeyEvent.KEYCODE_* integer values when ScanCode == 0.
    private static readonly Dictionary<int, KeyMapping> KeycodeMap = new()
    {
        // 0-9 (KEYCODE_0 = 7 .. KEYCODE_9 = 16)
        [7] = new(0x30, 0x0B, false),
        [8] = new(0x31, 0x02, false),
        [9] = new(0x32, 0x03, false),
        [10] = new(0x33, 0x04, false),
        [11] = new(0x34, 0x05, false),
        [12] = new(0x35, 0x06, false),
        [13] = new(0x36, 0x07, false),
        [14] = new(0x37, 0x08, false),
        [15] = new(0x38, 0x09, false),
        [16] = new(0x39, 0x0A, false),

        // D-pad (19..22)
        [19] = new(0x26, 0x48, true),
        [20] = new(0x28, 0x50, true),
        [21] = new(0x25, 0x4B, true),
        [22] = new(0x27, 0x4D, true),

        // A-Z (KEYCODE_A = 29 .. KEYCODE_Z = 54)
        [29] = new(0x41, 0x1E, false), // A
        [30] = new(0x42, 0x30, false), // B
        [31] = new(0x43, 0x2E, false), // C
        [32] = new(0x44, 0x20, false), // D
        [33] = new(0x45, 0x12, false), // E
        [34] = new(0x46, 0x21, false), // F
        [35] = new(0x47, 0x22, false), // G
        [36] = new(0x48, 0x23, false), // H
        [37] = new(0x49, 0x17, false), // I
        [38] = new(0x4A, 0x24, false), // J
        [39] = new(0x4B, 0x25, false), // K
        [40] = new(0x4C, 0x26, false), // L
        [41] = new(0x4D, 0x32, false), // M
        [42] = new(0x4E, 0x31, false), // N
        [43] = new(0x4F, 0x18, false), // O
        [44] = new(0x50, 0x19, false), // P
        [45] = new(0x51, 0x10, false), // Q
        [46] = new(0x52, 0x13, false), // R
        [47] = new(0x53, 0x1F, false), // S
        [48] = new(0x54, 0x14, false), // T
        [49] = new(0x55, 0x16, false), // U
        [50] = new(0x56, 0x2F, false), // V
        [51] = new(0x57, 0x11, false), // W
        [52] = new(0x58, 0x2D, false), // X
        [53] = new(0x59, 0x15, false), // Y
        [54] = new(0x5A, 0x2C, false), // Z

        // Punctuation & Whitespace
        [55] = new(0xBC, 0x33, false), // Comma
        [56] = new(0xBE, 0x34, false), // Period
        [57] = new(0xA4, 0x38, false), // AltLeft
        [58] = new(0xA5, 0x38, true),  // AltRight
        [59] = new(0xA0, 0x2A, false), // ShiftLeft
        [60] = new(0xA1, 0x36, false), // ShiftRight (non-extended)
        [61] = new(0x09, 0x0F, false), // Tab
        [62] = new(0x20, 0x39, false), // Space
        [66] = new(0x0D, 0x1C, false), // Enter
        [67] = new(0x08, 0x0E, false), // Del (Backspace)
        [68] = new(0xC0, 0x29, false), // Grave
        [69] = new(0xBD, 0x0C, false), // Minus
        [70] = new(0xBB, 0x0D, false), // Equals
        [71] = new(0xDB, 0x1A, false), // LeftBracket
        [72] = new(0xDD, 0x1B, false), // RightBracket
        [73] = new(0xDC, 0x2B, false), // Backslash
        [74] = new(0xBA, 0x27, false), // Semicolon
        [75] = new(0xDE, 0x28, false), // Apostrophe
        [76] = new(0xBF, 0x35, false), // Slash
        [82] = new(0x5D, 0x5D, true),  // Menu

        // Page / Editing / Modifiers / System
        [92] = new(0x21, 0x49, true),  // PageUp
        [93] = new(0x22, 0x51, true),  // PageDown
        [111] = new(0x1B, 0x01, false), // Escape
        [112] = new(0x2E, 0x53, true),  // ForwardDel (Delete)
        [113] = new(0xA2, 0x1D, false), // CtrlLeft
        [114] = new(0xA3, 0x1D, true),  // CtrlRight
        [115] = new(0x14, 0x3A, false), // CapsLock
        [116] = new(0x91, 0x46, false), // ScrollLock
        [117] = new(0x5B, 0x5B, true),  // MetaLeft
        [118] = new(0x5C, 0x5C, true),  // MetaRight
        [120] = new(0x2C, 0x37, true),  // SysRq / PrintScreen
        [121] = new(0x13, 0x00, false), // Break / Pause
        [122] = new(0x24, 0x47, true),  // MoveHome
        [123] = new(0x23, 0x4F, true),  // MoveEnd
        [124] = new(0x2D, 0x52, true),  // Insert

        // F1..F12 (131..142)
        [131] = new(0x70, 0x3B, false),
        [132] = new(0x71, 0x3C, false),
        [133] = new(0x72, 0x3D, false),
        [134] = new(0x73, 0x3E, false),
        [135] = new(0x74, 0x3F, false),
        [136] = new(0x75, 0x40, false),
        [137] = new(0x76, 0x41, false),
        [138] = new(0x77, 0x42, false),
        [139] = new(0x78, 0x43, false),
        [140] = new(0x79, 0x44, false),
        [141] = new(0x7A, 0x57, false),
        [142] = new(0x7B, 0x58, false),

        // Numpad (143..160)
        [143] = new(0x90, 0x45, false), // NumLock
        [144] = new(0x60, 0x52, false), // Numpad 0
        [145] = new(0x61, 0x4F, false), // Numpad 1
        [146] = new(0x62, 0x50, false), // Numpad 2
        [147] = new(0x63, 0x51, false), // Numpad 3
        [148] = new(0x64, 0x4B, false), // Numpad 4
        [149] = new(0x65, 0x4C, false), // Numpad 5
        [150] = new(0x66, 0x4D, false), // Numpad 6
        [151] = new(0x67, 0x47, false), // Numpad 7
        [152] = new(0x68, 0x48, false), // Numpad 8
        [153] = new(0x69, 0x49, false), // Numpad 9
        [154] = new(0x6F, 0x35, true),  // Numpad /
        [155] = new(0x6A, 0x37, false), // Numpad *
        [156] = new(0x6D, 0x4A, false), // Numpad -
        [157] = new(0x6B, 0x4E, false), // Numpad +
        [158] = new(0x6E, 0x53, false), // Numpad .
        [160] = new(0x0D, 0x1C, true),  // Numpad Enter

        // JIS / Korean (211..218)
        [211] = new(0xF3, 0x29, false), // ZenkakuHankaku
        [212] = new(0x15, 0x15, false), // Eisu (fallback)
        [213] = new(0x1D, 0x7B, false), // Muhenkan
        [214] = new(0x1C, 0x79, false), // Henkan
        [215] = new(0x15, 0x70, false), // KatakanaHiragana
        [216] = new(0xDC, 0x7D, false), // Yen
        [217] = new(0xC1, 0x73, false), // Ro
        [218] = new(0x15, 0xF2, false), // Kana / Hangul

        // F13..F24 (Android API 34+ KEYCODE_F13 = 327 .. KEYCODE_F24 = 338)
        [327] = new(0x7C, 0x64, false),
        [328] = new(0x7D, 0x65, false),
        [329] = new(0x7E, 0x66, false),
        [330] = new(0x7F, 0x67, false),
        [331] = new(0x80, 0x68, false),
        [332] = new(0x81, 0x69, false),
        [333] = new(0x82, 0x6A, false),
        [334] = new(0x83, 0x6B, false),
        [335] = new(0x84, 0x6C, false),
        [336] = new(0x85, 0x6D, false),
        [337] = new(0x86, 0x6E, false),
        [338] = new(0x87, 0x76, false),
    };

    public static IReadOnlyDictionary<int, KeyMapping> EvdevMappings => EvdevMap;
    public static IReadOnlyDictionary<int, KeyMapping> KeycodeMappings => KeycodeMap;

    public static bool TryMap(int scanCode, int keycode, out KeyMapping mapping)
    {
        if (scanCode > 0 && EvdevMap.TryGetValue(scanCode, out mapping))
            return true;

        if (keycode > 0 && KeycodeMap.TryGetValue(keycode, out mapping))
            return true;

        mapping = default;
        return false;
    }

    /// <summary>
    /// Identifies printable keys so diagnostic logs redact their keycode/scancode
    /// and never act as a keylogger.
    /// </summary>
    public static bool IsPrintableKeycode(int keycode) =>
        keycode is (>= 7 and <= 16)       // 0-9
            or (>= 29 and <= 54)          // A-Z
            or 55 or 56 or 62             // , . Space
            or (>= 68 and <= 76)          // ` - = [ ] \ ; ' /
            or (>= 144 and <= 158);       // Numpad 0-9 / * - + .
}
