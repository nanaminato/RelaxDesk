using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RelaxDesk.Viewer;

internal sealed class OfficeMotionDisplayState : IDisposable
{
    const int PowerBroadcast = 0x0218, PowerSettingChange = 0x8013;
    static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    readonly Window window;
    HwndSource? source;
    nint subscription;
    int? initial, latest;
    int offEvents;

    [DllImport("user32.dll")]
    static extern nint RegisterPowerSettingNotification(nint recipient, in Guid setting, uint flags);

    [DllImport("user32.dll")]
    static extern bool UnregisterPowerSettingNotification(nint subscription);

    public OfficeMotionDisplayState(Window window)
    {
        this.window = window;
        window.SourceInitialized += Attach;
    }

    void Attach(object? sender, EventArgs args)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource hwnd) return;
        source = hwnd;
        hwnd.AddHook(ObservePowerSetting);
        subscription = RegisterPowerSettingNotification(hwnd.Handle, SessionDisplayStatus, 0);
    }

    nint ObservePowerSetting(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == PowerBroadcast && wParam == PowerSettingChange && lParam != 0 &&
            Marshal.PtrToStructure<Guid>(lParam) == SessionDisplayStatus && Marshal.ReadInt32(lParam, 16) == sizeof(int))
        {
            int state = Marshal.ReadInt32(lParam, 20);
            if (state == 0 && latest != 0) offEvents++;
            initial ??= state;
            latest = state;
        }
        return 0;
    }

    public void Report() => Console.WriteLine($"office_motion_display initial={Name(initial)} latest={Name(latest)} off_events={offEvents}");

    static string Name(int? state) => state switch { 0 => "off", 1 => "on", 2 => "dimmed", _ => "unknown" };

    public void Dispose()
    {
        window.SourceInitialized -= Attach;
        if (subscription != 0) _ = UnregisterPowerSettingNotification(subscription);
        if (source is { IsDisposed: false }) source.RemoveHook(ObservePowerSetting);
    }
}
