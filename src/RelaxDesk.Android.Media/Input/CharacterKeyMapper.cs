namespace RelaxDesk.Mobile.Media.Input;

public readonly record struct CharacterKeyMapping(
    int VirtualKey,
    int ScanCode,
    bool Extended,
    bool RequiresShift,
    bool LayoutSafeForPlainText);

/// <summary>
/// Maps single characters submitted by Android soft keyboards to Windows
/// (VirtualKey, Set-1 ScanCode, Extended) tuples.
/// Distinguishes layout-safe plain-text keys from layout-sensitive punctuation
/// so non-US Windows keyboard layouts are never assumed for ordinary text.
/// </summary>
public static class CharacterKeyMapper
{
    public static bool TryMapForShortcut(char c, out CharacterKeyMapping mapping)
    {
        if (TryMapCore(c, out mapping))
            return true;
        mapping = default;
        return false;
    }

    public static bool TryMapForPlainText(char c, out CharacterKeyMapping mapping)
    {
        if (TryMapCore(c, out mapping) && mapping.LayoutSafeForPlainText)
            return true;
        mapping = default;
        return false;
    }

    private static bool TryMapCore(char c, out CharacterKeyMapping mapping)
    {
        if (c is >= 'a' and <= 'z')
        {
            int upper = c - ('a' - 'A');
            mapping = new(upper, LetterScanCode((char)upper), false, RequiresShift: false, LayoutSafeForPlainText: true);
            return true;
        }

        if (c is >= 'A' and <= 'Z')
        {
            mapping = new(c, LetterScanCode(c), false, RequiresShift: true, LayoutSafeForPlainText: true);
            return true;
        }

        if (c is >= '0' and <= '9')
        {
            mapping = new(c, DigitScanCode(c), false, RequiresShift: false, LayoutSafeForPlainText: true);
            return true;
        }

        switch (c)
        {
            case ' ':
                mapping = new(0x20, 0x39, false, false, LayoutSafeForPlainText: true);
                return true;
            case '\t':
                mapping = new(0x09, 0x0F, false, false, LayoutSafeForPlainText: true);
                return true;
            case '\r':
            case '\n':
                mapping = new(0x0D, 0x1C, false, false, LayoutSafeForPlainText: true);
                return true;

            // Punctuation: usable for shortcut chords (e.g. Ctrl+/, Ctrl+-, Ctrl+=, Ctrl+[),
            // but marked LayoutSafeForPlainText=false so plain text uses Unicode on non-US layouts.
            case '`':
                mapping = new(0xC0, 0x29, false, false, false);
                return true;
            case '~':
                mapping = new(0xC0, 0x29, false, true, false);
                return true;
            case '-':
                mapping = new(0xBD, 0x0C, false, false, false);
                return true;
            case '_':
                mapping = new(0xBD, 0x0C, false, true, false);
                return true;
            case '=':
                mapping = new(0xBB, 0x0D, false, false, false);
                return true;
            case '+':
                mapping = new(0xBB, 0x0D, false, true, false);
                return true;
            case '[':
                mapping = new(0xDB, 0x1A, false, false, false);
                return true;
            case '{':
                mapping = new(0xDB, 0x1A, false, true, false);
                return true;
            case ']':
                mapping = new(0xDD, 0x1B, false, false, false);
                return true;
            case '}':
                mapping = new(0xDD, 0x1B, false, true, false);
                return true;
            case '\\':
                mapping = new(0xDC, 0x2B, false, false, false);
                return true;
            case '|':
                mapping = new(0xDC, 0x2B, false, true, false);
                return true;
            case ';':
                mapping = new(0xBA, 0x27, false, false, false);
                return true;
            case ':':
                mapping = new(0xBA, 0x27, false, true, false);
                return true;
            case '\'':
                mapping = new(0xDE, 0x28, false, false, false);
                return true;
            case '"':
                mapping = new(0xDE, 0x28, false, true, false);
                return true;
            case ',':
                mapping = new(0xBC, 0x33, false, false, false);
                return true;
            case '<':
                mapping = new(0xBC, 0x33, false, true, false);
                return true;
            case '.':
                mapping = new(0xBE, 0x34, false, false, false);
                return true;
            case '>':
                mapping = new(0xBE, 0x34, false, true, false);
                return true;
            case '/':
                mapping = new(0xBF, 0x35, false, false, false);
                return true;
            case '?':
                mapping = new(0xBF, 0x35, false, true, false);
                return true;
            default:
                mapping = default;
                return false;
        }
    }

    private static int LetterScanCode(char upper) => upper switch
    {
        'A' => 0x1E, 'B' => 0x30, 'C' => 0x2E, 'D' => 0x20, 'E' => 0x12, 'F' => 0x21,
        'G' => 0x22, 'H' => 0x23, 'I' => 0x17, 'J' => 0x24, 'K' => 0x25, 'L' => 0x26,
        'M' => 0x32, 'N' => 0x31, 'O' => 0x18, 'P' => 0x19, 'Q' => 0x10, 'R' => 0x13,
        'S' => 0x1F, 'T' => 0x14, 'U' => 0x16, 'V' => 0x2F, 'W' => 0x11, 'X' => 0x2D,
        'Y' => 0x15, 'Z' => 0x2C, _ => 0
    };

    private static int DigitScanCode(char digit) => digit switch
    {
        '0' => 0x0B, '1' => 0x02, '2' => 0x03, '3' => 0x04, '4' => 0x05,
        '5' => 0x06, '6' => 0x07, '7' => 0x08, '8' => 0x09, '9' => 0x0A, _ => 0
    };
}
