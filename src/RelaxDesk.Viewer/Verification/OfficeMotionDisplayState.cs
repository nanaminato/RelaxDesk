using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RelaxDesk.Viewer;

internal sealed class OfficeMotionDisplayState : IDisposable
{
    const int PowerBroadcast = 0x0218, PowerSettingChange = 0x8013;
    static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    readonly Window _window;
    HwndSource? _source;
    nint _subscription;
    int? _initial, _latest;
    int _offEvents;

    [DllImport("user32.dll")]
    static extern nint RegisterPowerSettingNotification(nint recipient, in Guid setting, uint flags);

    [DllImport("user32.dll")]
    static extern bool UnregisterPowerSettingNotification(nint subscription);

    public OfficeMotionDisplayState(Window window)
    {
        this._window = window;
        window.SourceInitialized += Attach;
    }

    void Attach(object? sender, EventArgs args)
    {
        if (PresentationSource.FromVisual(_window) is not HwndSource hwnd) return;
        _source = hwnd;
        hwnd.AddHook(ObservePowerSetting);
        _subscription = RegisterPowerSettingNotification(hwnd.Handle, SessionDisplayStatus, 0);
    }

    nint ObservePowerSetting(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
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

    static string Name(int? state) => state switch { 0 => "off", 1 => "on", 2 => "dimmed", _ => "unknown" };

    public void Dispose()
    {
        _window.SourceInitialized -= Attach;
        if (_subscription != 0) _ = UnregisterPowerSettingNotification(_subscription);
        if (_source is { IsDisposed: false }) _source.RemoveHook(ObservePowerSetting);
    }
}
