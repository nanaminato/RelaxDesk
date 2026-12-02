using System.Runtime.InteropServices;

namespace RelaxPack.Bootstrapper;

internal static partial class InstallerDialogs
{
    private const uint Information = 0x40;
    private const uint Error = 0x10;
    public static void Show(string title, string message, bool failed = false) =>
        MessageBox(0, message, title, failed ? Error : Information);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint window, string text, string caption, uint type);
}
