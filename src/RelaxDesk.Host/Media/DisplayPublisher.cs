using RelaxDesk.Core.Display;

namespace RelaxDesk.Host.Media;

internal sealed class DisplayPublisher(
    Action<DisplaySessionInfo, bool> send,
    Action<long, long>? bindInput)
{
    public void Publish(DisplaySessionInfo state, bool topology, long desktopEpoch)
    {
        // A resize advances the display generation even on the same desktop.
        // Bind before the Viewer can acknowledge the new generation.
        bindInput?.Invoke(desktopEpoch, state.Generation);
        send(state, topology);
    }
}
