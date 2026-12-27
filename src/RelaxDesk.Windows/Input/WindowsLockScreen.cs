using System.Runtime.InteropServices;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Input;

// Windows 11 may show LockApp on Default while WTS already reports locked.
// The ordinary Host can request the credential screen after broker proof.
// Never expose Default pixels or forward Viewer input during this step.
internal static class WindowsLockScreen
{
    private static readonly string LockAppPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        "SystemApps", "Microsoft.LockApp_cw5n1h2txyewy", "LockApp.exe");

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, NativeInput[] input, int size);

    internal static bool IsCurtain(WindowsSessionSnapshot snapshot) =>
        snapshot.IsActiveLockedConsole && !snapshot.AllowSecureDesktop &&
        snapshot.ThreadDesktop == "Default" && snapshot.InputDesktop == "Default";

    internal static bool CanDismiss(WindowsSessionSnapshot original, WindowsSessionSnapshot current,
        Func<bool> lockAppForeground, Func<int, short> keyState) =>
        IsCurtain(original) && IsCurtain(current) && current.SessionChangeFrom(original) is null &&
        !Win32ForegroundContextProvider.HasAnyLocalModifierDown(keyState) &&
        (keyState(0x20) & 0x8000) == 0 && lockAppForeground();

    internal static void RequestSignIn(CancellationToken token, Action<string> log)
    {
        var original = WindowsSessionAccess.Read();
        if (!IsCurtain(original)) return;
        WindowsInputPrivilege.EnsureOrdinaryProcess();
        NativeInput[] space = [
            new() { Type = 1, Value = new() { Keyboard = new() { Key = 0x20 } } },
            new() { Type = 1, Value = new() { Keyboard = new() { Key = 0x20, Flags = 2 } } }
        ];
        token.ThrowIfCancellationRequested();
        if (!CanDismiss(original, WindowsSessionAccess.Read(),
            () => WindowsUacDesktop.IsForegroundImage(LockAppPath), GetAsyncKeyState))
        {
            log("locked_console_curtain result=unverified");
            return;
        }
        // Submit a single fixed gesture as a batch. Only the SYSTEM worker
        // can verify that Winlogon actually became the active desktop.
        uint sent = SendInput(2, space, Marshal.SizeOf<NativeInput>());
        if (sent == 1) _ = SendInput(1, [space[1]], Marshal.SizeOf<NativeInput>());
        log($"locked_console_curtain result={(sent == 2 ? "submitted" : "blocked")}");
    }
}
