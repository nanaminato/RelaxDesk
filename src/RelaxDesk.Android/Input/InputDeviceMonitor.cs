using Android.Content;
using Android.Hardware.Input;
using Android.OS;
using Android.Views;

namespace RelaxDesk.Mobile;

internal readonly record struct InputDeviceSummary(int Id, string Name, bool IsExternal, bool IsKeyboard, bool IsMouse, bool IsTouchpad);

/// <summary>
/// Monitors InputManager device add/remove/change events during an active session
/// so removed devices immediately release their held inputs and scroll remainders.
/// </summary>
internal sealed class InputDeviceMonitor : Java.Lang.Object, InputManager.IInputDeviceListener
{
    readonly InputManager? inputManager;
    readonly Action<int> onDeviceRemoved;
    readonly Action<InputDeviceSummary>? onExternalDeviceDetected;
    readonly InputTrace trace;
    bool registered;

    public InputDeviceMonitor(Context context, InputTrace trace, Action<int> onDeviceRemoved,
        Action<InputDeviceSummary>? onExternalDeviceDetected = null)
    {
        inputManager = context.GetSystemService(Context.InputService) as InputManager;
        this.trace = trace;
        this.onDeviceRemoved = onDeviceRemoved;
        this.onExternalDeviceDetected = onExternalDeviceDetected;
    }

    public void Start(Handler? handler)
    {
        if (registered || inputManager is null) return;
        inputManager.RegisterInputDeviceListener(this, handler);
        registered = true;
    }

    public void Stop()
    {
        if (!registered || inputManager is null) return;
        inputManager.UnregisterInputDeviceListener(this);
        registered = false;
    }

    public void OnInputDeviceAdded(int deviceId)
    {
        var summary = Describe(InputDevice.GetDevice(deviceId));
        if (summary is { } info)
        {
            trace.LogDeviceEvent("added", deviceId, $"ext={info.IsExternal} kb={info.IsKeyboard} mouse={info.IsMouse} tp={info.IsTouchpad}");
            if (info.IsExternal && (info.IsKeyboard || info.IsMouse || info.IsTouchpad))
                onExternalDeviceDetected?.Invoke(info);
        }
    }

    public void OnInputDeviceChanged(int deviceId)
    {
        var summary = Describe(InputDevice.GetDevice(deviceId));
        if (summary is { } info)
            trace.LogDeviceEvent("changed", deviceId, $"ext={info.IsExternal} kb={info.IsKeyboard} mouse={info.IsMouse} tp={info.IsTouchpad}");
    }

    public void OnInputDeviceRemoved(int deviceId)
    {
        trace.LogDeviceEvent("removed", deviceId, "");
        onDeviceRemoved(deviceId);
    }

    public static List<InputDeviceSummary> EnumerateDevices()
    {
        List<InputDeviceSummary> result = [];
        int[]? ids = InputDevice.GetDeviceIds();
        if (ids is null) return result;
        foreach (int id in ids)
        {
            var info = Describe(InputDevice.GetDevice(id));
            if (info is { } item && (item.IsKeyboard || item.IsMouse || item.IsTouchpad))
                result.Add(item);
        }
        return result;
    }

    public static InputDeviceSummary? Describe(InputDevice? device)
    {
        if (device is null || device.IsVirtual) return null;
        int sources = (int)device.Sources;
        bool isKeyboard = (int)device.KeyboardType == RelaxDesk.Mobile.Media.Input.AndroidInputConstants.KeyboardTypeAlphabetic ||
            (sources & (int)InputSourceType.Keyboard) == (int)InputSourceType.Keyboard;
        bool isMouse = (sources & (int)InputSourceType.Mouse) == (int)InputSourceType.Mouse;
        bool isTouchpad = (sources & (int)InputSourceType.Touchpad) == (int)InputSourceType.Touchpad;
        bool isExternal = OperatingSystem.IsAndroidVersionAtLeast(29) && device.IsExternal;
        string name = string.IsNullOrWhiteSpace(device.Name) ? $"Device #{device.Id}" : device.Name;
        return new InputDeviceSummary(device.Id, name, isExternal, isKeyboard, isMouse, isTouchpad);
    }
}
