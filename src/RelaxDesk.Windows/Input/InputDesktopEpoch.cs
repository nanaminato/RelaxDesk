using System.Runtime.InteropServices;

namespace RelaxDesk.Windows.Input;

// WinEvent delivery needs a message loop. Keep it off the input thread, which
// can change desktop and can be busy planning a long string during a switch.
internal static class InputDesktopEpoch
{
    private const uint DesktopSwitch = 0x0020;
    private static readonly Lazy<bool> Started = new(Start);
    private static long _epoch;

    internal static long Current => Started.Value ? Volatile.Read(ref _epoch) : 0;

    private delegate void WinEvent(nint hook, uint kind, nint window, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern unsafe int GetMessage(void* message, nint window, uint min, uint max);

    private static bool Start()
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => MonitorDesktop(ready)) { Name = "RelaxDesk desktop switch", IsBackground = true };
        thread.Start();
        return ready.Task.Wait(TimeSpan.FromSeconds(2)) && ready.Task.Result;
    }

    internal static void Switched() => Interlocked.Increment(ref _epoch);

    private static unsafe void MonitorDesktop(TaskCompletionSource<bool> ready)
    {
        WinEvent callback = (_, _, _, _, _, _, _) => Switched();
        nint hook = SetWinEventHook(DesktopSwitch, DesktopSwitch, 0, callback, 0, 0, 0);
        if (hook == 0) { ready.SetResult(false); return; }
        try
        {
            Switched();
            ready.SetResult(true);
            byte* message = stackalloc byte[64]; // MSG on x86/x64/arm64
            while (GetMessage(message, 0, 0, 0) > 0) { }
        }
        finally
        {
            Volatile.Write(ref _epoch, 0);
            UnhookWinEvent(hook);
            GC.KeepAlive(callback);
        }
    }
}
