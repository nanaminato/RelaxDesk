using RelaxDesk.Core.Input;

namespace RelaxDesk.Mobile.Media.Input;

/// <summary>
/// Reconciles Android MotionEvent ButtonState bitmasks per device into deterministic
/// RemoteInput button transitions. Prevents duplicate presses/releases when Android
/// emits both Touch and GenericMotion events for a single physical click.
/// </summary>
public sealed class MouseButtonReconciler
{
    private static readonly (int Mask, int RemoteButton)[] ButtonOrder =
    [
        (AndroidInputConstants.ButtonPrimary, 1),
        (AndroidInputConstants.ButtonSecondary, 2),
        (AndroidInputConstants.ButtonTertiary, 3),
        (AndroidInputConstants.ButtonBack, 4),
        (AndroidInputConstants.ButtonForward, 5)
    ];

    private readonly Dictionary<int, int> _lastState = new();

    public int DuplicateSuppressedCount { get; private set; }

    public int GetHeldMask(int deviceId) => _lastState.TryGetValue(deviceId, out int mask) ? mask : 0;

    public bool HasAnyHeldButtons()
    {
        foreach (int mask in _lastState.Values)
        {
            if (mask != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Computes button transitions for a device event.
    /// Releases are emitted before presses in fixed Primary..Forward order.
    /// When <paramref name="allowNewPresses"/> is false (e.g. pointer outside video bounds),
    /// new presses are suppressed while releases of already-held buttons still emit.
    /// </summary>
    public RemoteInput[] Reconcile(int deviceId, int rawButtonState, bool allowNewPresses)
    {
        int current = rawButtonState & (
            AndroidInputConstants.ButtonPrimary |
            AndroidInputConstants.ButtonSecondary |
            AndroidInputConstants.ButtonTertiary |
            AndroidInputConstants.ButtonBack |
            AndroidInputConstants.ButtonForward);

        int previous = _lastState.TryGetValue(deviceId, out int prev) ? prev : 0;

        // If outside video bounds, mask out any newly pressed bits so they do not stick or emit
        int effective = allowNewPresses ? current : (current & previous);

        int changed = effective ^ previous;
        if (changed == 0)
        {
            if (current != 0 && current == previous)
                DuplicateSuppressedCount++;
            return [];
        }

        List<RemoteInput> transitions = new(5);

        // Emit releases first
        for (int i = 0; i < ButtonOrder.Length; i++)
        {
            var (mask, button) = ButtonOrder[i];
            if ((changed & mask) != 0 && (effective & mask) == 0)
                transitions.Add(new RemoteInput("button", Button: button, Up: true));
        }

        // Emit presses second
        for (int i = 0; i < ButtonOrder.Length; i++)
        {
            var (mask, button) = ButtonOrder[i];
            if ((changed & mask) != 0 && (effective & mask) != 0)
                transitions.Add(new RemoteInput("button", Button: button, Up: false));
        }

        if (effective == 0) _lastState.Remove(deviceId);
        else _lastState[deviceId] = effective;

        return transitions.ToArray();
    }

    public RemoteInput[] CancelDevice(int deviceId) => Reconcile(deviceId, 0, allowNewPresses: false);

    public void RemoveDevice(int deviceId) => _lastState.Remove(deviceId);

    public void Reset()
    {
        _lastState.Clear();
    }
}
