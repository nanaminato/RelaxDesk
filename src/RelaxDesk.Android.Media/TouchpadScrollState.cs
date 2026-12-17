namespace RelaxDesk.Mobile.Media;

/// <summary>
/// Converts finger travel on the touchpad into Windows wheel deltas.
/// Vertical finger movement follows natural scrolling: dragging down scrolls up.
/// Horizontal movement is reversed the same way for content that follows the finger.
/// </summary>
public sealed class TouchpadScrollState
{
    public const int WheelDelta = 120;
    public const int MaximumStep = 1200;
    double remainderX, remainderY;

    public void Reset()
    {
        remainderX = remainderY = 0;
    }

    public (int WheelX, int WheelY) Accumulate(float dx, float dy, float pixelsPerNotch)
    {
        if (!float.IsFinite(dx) || !float.IsFinite(dy) || !float.IsFinite(pixelsPerNotch) ||
            pixelsPerNotch <= 0) return (0, 0);
        double step = Math.Max(1.0, pixelsPerNotch);
        double totalY = remainderY + dy / step * WheelDelta;
        double totalX = remainderX - dx / step * WheelDelta;
        int wheelY = 0, wheelX = 0;
        // Emit complete wheel notches so every Windows application sees the
        // standard WHEEL_DELTA unit rather than an unfamiliar partial delta.
        if (Math.Abs(totalY) >= WheelDelta)
        {
            wheelY = Math.Clamp((int)(Math.Truncate(totalY / WheelDelta) * WheelDelta),
                -MaximumStep, MaximumStep);
            totalY = Math.Clamp(totalY - wheelY, -MaximumStep, MaximumStep);
        }
        if (Math.Abs(totalX) >= WheelDelta)
        {
            wheelX = Math.Clamp((int)(Math.Truncate(totalX / WheelDelta) * WheelDelta),
                -MaximumStep, MaximumStep);
            totalX = Math.Clamp(totalX - wheelX, -MaximumStep, MaximumStep);
        }
        remainderY = totalY;
        remainderX = totalX;
        return (wheelX, wheelY);
    }
}
