namespace RelaxDesk.Mobile.Media.Input;

public enum ScrollEmissionMode
{
    StandardNotch = 0,
    Precision = 1
}

/// <summary>
/// Per-device, per-axis fractional scroll accumulator.
/// Preserves sub-notch scroll deltas across events instead of rounding them away.
/// </summary>
public sealed class ScrollAccumulator
{
    public const int WheelDelta = 120;
    public const int MaximumStep = 1200;

    private sealed class DeviceState
    {
        public double RemainderX;
        public double RemainderY;
    }

    private readonly Dictionary<int, DeviceState> _devices = new();

    public ScrollEmissionMode Mode { get; set; } = ScrollEmissionMode.StandardNotch;

    /// <summary>
    /// Accumulates standard mouse wheel axis values (Android AXIS_HSCROLL / AXIS_VSCROLL,
    /// where 1.0 corresponds to one Windows WHEEL_DELTA = 120).
    /// </summary>
    public (int WheelX, int WheelY) AccumulateAxis(int deviceId, float axisX, float axisY)
    {
        if (!float.IsFinite(axisX)) axisX = 0f;
        if (!float.IsFinite(axisY)) axisY = 0f;
        if (axisX == 0f && axisY == 0f) return (0, 0);

        return AccumulateWheelUnits(deviceId, axisX * WheelDelta, axisY * WheelDelta);
    }

    /// <summary>
    /// Accumulates pixel scroll distances (e.g. Android 14+ AXIS_GESTURE_SCROLL_X/Y_DISTANCE)
    /// converted by <paramref name="pixelsPerNotch"/>.
    /// </summary>
    public (int WheelX, int WheelY) AccumulatePixels(int deviceId, float dxPixels, float dyPixels, float pixelsPerNotch)
    {
        if (!float.IsFinite(dxPixels) || !float.IsFinite(dyPixels) || !float.IsFinite(pixelsPerNotch) || pixelsPerNotch <= 0f)
            return (0, 0);

        double step = Math.Max(1.0, pixelsPerNotch);
        return AccumulateWheelUnits(deviceId, dxPixels / step * WheelDelta, dyPixels / step * WheelDelta);
    }

    private (int WheelX, int WheelY) AccumulateWheelUnits(int deviceId, double deltaX, double deltaY)
    {
        if (!_devices.TryGetValue(deviceId, out var state))
        {
            state = new DeviceState();
            _devices[deviceId] = state;
        }

        double totalX = state.RemainderX + deltaX;
        double totalY = state.RemainderY + deltaY;

        int emitX = Emit(ref totalX);
        int emitY = Emit(ref totalY);

        state.RemainderX = Math.Clamp(totalX, -MaximumStep, MaximumStep);
        state.RemainderY = Math.Clamp(totalY, -MaximumStep, MaximumStep);
        return (emitX, emitY);
    }

    private int Emit(ref double total)
    {
        if (Mode == ScrollEmissionMode.Precision)
        {
            int units = Math.Clamp((int)Math.Truncate(total), -MaximumStep, MaximumStep);
            if (units != 0) total -= units;
            return units;
        }

        if (Math.Abs(total) < WheelDelta)
            return 0;

        int notches = Math.Clamp((int)(Math.Truncate(total / WheelDelta) * WheelDelta), -MaximumStep, MaximumStep);
        total -= notches;
        return notches;
    }

    public void ResetDevice(int deviceId) => _devices.Remove(deviceId);

    public void Reset() => _devices.Clear();
}
