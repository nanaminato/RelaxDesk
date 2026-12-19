using Android.Views;
using RelaxDesk.Mobile.Media.Input;

namespace RelaxDesk.Mobile;

/// <summary>
/// Privacy-preserving diagnostic logger for external input events (M0).
/// Active only when DiagnosticLogPreference.Enabled is true; bounded to 2000 entries per session.
/// Never logs coordinates, printable keycodes/scancodes, IME text, or device descriptors.
/// </summary>
internal sealed class InputTrace
{
    const string Tag = "RelaxDesk.Input";
    const int MaximumEntries = 2000;

    int loggedCount;
    int suppressedCount;

    public void Reset()
    {
        loggedCount = 0;
        suppressedCount = 0;
    }

    public void LogMotion(MotionEvent ev, InputRoute route, bool insideVideo, bool consumed)
    {
        if (!DiagnosticLogPreference.Enabled) return;
        if (!TryReserveSlot()) return;

        int toolType = ev.PointerCount > 0 ? (int)ev.GetToolType(ev.ActionIndex) : 0;
        int classification = OperatingSystem.IsAndroidVersionAtLeast(34) ? (int)ev.Classification : 0;
        global::Android.Util.Log.Info(Tag,
            $"motion dev={ev.DeviceId} src=0x{(int)ev.Source:X} tool={toolType} cls={classification} " +
            $"act={ev.ActionMasked} abtn=0x{(int)ev.ActionButton:X} btn=0x{(int)ev.ButtonState:X} " +
            $"route={route} inside={(insideVideo ? 1 : 0)} consumed={(consumed ? 1 : 0)}");
    }

    public void LogKey(KeyEvent ev, InputRoute route, bool consumed, string mode)
    {
        if (!DiagnosticLogPreference.Enabled) return;
        if (!TryReserveSlot()) return;

        int kc = (int)ev.KeyCode;
        bool printable = AndroidKeyTable.IsPrintableKeycode(kc);
        string keyInfo = printable ? "printable" : $"kc={kc} sc={ev.ScanCode}";
        global::Android.Util.Log.Info(Tag,
            $"key dev={ev.DeviceId} src=0x{(int)ev.Source:X} act={ev.Action} {keyInfo} " +
            $"rep={ev.RepeatCount} meta=0x{(int)ev.MetaState:X} mode={mode} route={route} consumed={(consumed ? 1 : 0)}");
    }

    public void LogRelease(string reason, int releasedCount, int duplicateButtons, int orphanReleases)
    {
        if (!DiagnosticLogPreference.Enabled) return;
        if (!TryReserveSlot()) return;

        global::Android.Util.Log.Info(Tag,
            $"release reason={reason} count={releasedCount} dupBtn={duplicateButtons} orphanUp={orphanReleases}");
    }

    public void LogDeviceEvent(string action, int deviceId, string summary)
    {
        if (!DiagnosticLogPreference.Enabled) return;
        if (!TryReserveSlot()) return;

        global::Android.Util.Log.Info(Tag, $"device action={action} dev={deviceId} {summary}");
    }

    public void LogIme(string action, KeyboardInputMode mode, int textLength, int modMask, string routeKind, int packetCount)
    {
        if (!DiagnosticLogPreference.Enabled) return;
        if (!TryReserveSlot()) return;

        // Privacy guarantee: never log actual text content or characters.
        global::Android.Util.Log.Info(Tag,
            $"ime act={action} mode={mode} len={textLength} mods=0x{modMask:X2} route={routeKind} out={packetCount}");
    }

    public void LogModifier(RemoteModifier modifier, ModifierLatchState state, int modMask, int packetCount)
    {
        if (!DiagnosticLogPreference.Enabled) return;
        if (!TryReserveSlot()) return;

        global::Android.Util.Log.Info(Tag,
            $"mod key={modifier} state={state} mask=0x{modMask:X2} out={packetCount}");
    }

    bool TryReserveSlot()
    {
        if (loggedCount < MaximumEntries)
        {
            loggedCount++;
            return true;
        }
        suppressedCount++;
        if (suppressedCount == 1)
            global::Android.Util.Log.Info(Tag, $"trace_limit_reached max={MaximumEntries}");
        return false;
    }
}
