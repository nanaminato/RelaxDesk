using System.Net.NetworkInformation;
using System.Globalization;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Windows.Viewer;

internal static class ViewerHeartbeat
{
    internal static TimeSpan Interval(SessionClient client) =>
        TimeSpan.FromSeconds(client.Video.TransportName == "UDP" ? 1 : 5);

    // A stall probe can carry the sequence of the last frame written by the
    // Host. It is not an RTT heartbeat and must not feed adaptation twice.
    internal static double? Receive(SessionClient client, Packet packet, VideoStallRecovery stall,
        long lastReceived, ControlRoundTrip roundTrip, PipelineMetrics metrics, out bool valid)
    {
        long written = 0;
        bool sampled = client.CanRebindVideo && long.TryParse(packet.Text, NumberStyles.None,
            CultureInfo.InvariantCulture, out written);
        valid = packet == new Packet("pong-v2", packet.Sequence, Text: sampled ? packet.Text : null,
            QuicSend: packet.QuicSend, VideoQueue: packet.VideoQueue,
            VideoFallbackReason: packet.VideoFallbackReason, AudioSendQueue: packet.AudioSendQueue);
        if (valid && stall.Acknowledge(packet.Sequence, Environment.TickCount64,
                packet.VideoQueue is { Depth: > 0 }, sampled && written > lastReceived)) return null;
        if (roundTrip.Reply(packet.Sequence) is not { } rtt) return null;
        client.ObserveControlPong(packet);
        client.Latency.Pong(rtt, client.SupportsMediaClock ? packet.VideoQueue?.Clock100Ns : null);
        metrics.Add("control_rtt", rtt);
        return rtt;
    }
}

// The OS events are process-wide. Subscribe only for the lifetime of an
// established attempt. Callbacks only mark the thread-safe Core probe.
internal sealed class ViewerNetworkSubscription : IDisposable
{
    private readonly NetworkChangeProbe _probe;

    internal ViewerNetworkSubscription(NetworkChangeProbe probe)
    {
        _probe = probe;
        NetworkChange.NetworkAddressChanged += Changed;
        try { NetworkChange.NetworkAvailabilityChanged += Changed; }
        catch
        {
            NetworkChange.NetworkAddressChanged -= Changed;
            throw;
        }
    }

    private void Changed(object? sender, EventArgs args) => _probe.Notify();

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= Changed;
        NetworkChange.NetworkAvailabilityChanged -= Changed;
    }
}
