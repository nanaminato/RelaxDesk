using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RelaxDesk.Viewer.Verification;

internal sealed class OfficeMotionDisplayState : IDisposable
{
    private const int PowerBroadcast = 0x0218, PowerSettingChange = 0x8013;
    private static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private readonly Window _window;
    private HwndSource? _source;
    private nint _subscription;
    private int? _initial, _latest;
    private int _offEvents;

    [DllImport("user32.dll")]
    private static extern nint RegisterPowerSettingNotification(nint recipient, in Guid setting, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnregisterPowerSettingNotification(nint subscription);

    public OfficeMotionDisplayState(Window window)
    {
        this._window = window;
        window.SourceInitialized += Attach;
    }

    private void Attach(object? sender, EventArgs args)
    {
        if (PresentationSource.FromVisual(_window) is not HwndSource hwnd) return;
        _source = hwnd;
        hwnd.AddHook(ObservePowerSetting);
        _subscription = RegisterPowerSettingNotification(hwnd.Handle, SessionDisplayStatus, 0);
    }

    private nint ObservePowerSetting(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == PowerBroadcast && wParam == PowerSettingChange && lParam != 0 &&
            Marshal.PtrToStructure<Guid>(lParam) == SessionDisplayStatus && Marshal.ReadInt32(lParam, 16) == sizeof(int))
        {
            int state = Marshal.ReadInt32(lParam, 20);
            if (state == 0 && _latest != 0) _offEvents++;
            _initial ??= state;
            _latest = state;
        }
        return 0;
    }

    public void Report() => Console.WriteLine($"office_motion_display initial={Name(_initial)} latest={Name(_latest)} off_events={_offEvents}");

    private static string Name(int? state) => state switch { 0 => "off", 1 => "on", 2 => "dimmed", _ => "unknown" };

    public void Dispose()
    {
        _window.SourceInitialized -= Attach;
        if (_subscription != 0) _ = UnregisterPowerSettingNotification(_subscription);
        if (_source is { IsDisposed: false }) _source.RemoveHook(ObservePowerSetting);
    }
}
