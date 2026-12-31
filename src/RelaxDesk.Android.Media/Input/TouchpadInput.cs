using RelaxDesk.Core.Input;

namespace RelaxDesk.Mobile.Media.Input;

public static class TouchpadInput
{
    // The host pointer can move independently (local mouse, VM capture).
    // Reassert the displayed position on press, never on drag release.
    public static bool TryPress(ViewportMapper viewport, InputOwnershipTracker? ownership,
        RemoteInput button, Func<RemoteInput, bool> send)
    {
        if (button is not { Kind: "button", Up: false } ||
            !viewport.TryGetFittedRect(out _, out _, out _, out _)) return false;
        if (ownership != null && ownership.Press(InputOwner.Touch, button) == null) return false;

        var position = new RemoteInput("move", X: viewport.CursorNormalizedX, Y: viewport.CursorNormalizedY);
        if (send(position) && send(button)) return true;
        ownership?.Release(InputOwner.Touch, button);
        return false;
    }
}
