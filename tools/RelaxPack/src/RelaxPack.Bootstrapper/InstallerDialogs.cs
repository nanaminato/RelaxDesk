using System.Runtime.InteropServices;

namespace RelaxPack.Bootstrapper;

internal static partial class InstallerDialogs
{
    private const uint YesNo = 0x4;
    private const uint DefaultSecond = 0x100;
    private const uint Information = 0x40;
    private const uint Error = 0x10;
    private const int Yes = 6;

    public static bool Confirm(string title, string message) =>
        MessageBox(0, message, title, YesNo | DefaultSecond | Information) == Yes;

    public static bool ChooseComponent(string title, string message, bool selected)
    {
        const uint yesNoCancel = 0x3;
        const int no = 7;
        return MessageBox(0, message, title, yesNoCancel | Information | (selected ? 0 : DefaultSecond)) switch
        {
            Yes => true,
            no => false,
            _ => throw new OperationCanceledException()
        };
    }

    public static void Show(string title, string message, bool failed = false) =>
        MessageBox(0, message, title, failed ? Error : Information);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint window, string text, string caption, uint type);
}
