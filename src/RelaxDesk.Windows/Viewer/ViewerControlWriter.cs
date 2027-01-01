using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Windows.Viewer;

// One writer per connection attempt. Count inputs at dequeue, after adjacent
// pointer moves have been coalesced, so both stall detectors see the same signal.
internal sealed class ViewerControlWriter
{
    private long _inputPackets;
    internal long InputPackets => Interlocked.Read(ref _inputPackets);

    internal static async Task Probe(SessionClient client, Packet offer, Func<Packet, bool> enqueue,
        CancellationToken cancellation)
    {
        var result = await client.ProbeQuicRecovery(offer, cancellation, description =>
        {
            if (!enqueue(description)) throw new IOException("ICE recovery description could not be queued");
        });
        if (!enqueue(result)) throw new IOException("QUIC recovery result could not be queued");
    }

    internal async Task Run(SessionClient client, OutgoingControlQueue queue, PipelineMetrics metrics,
        CancellationToken cancellation, Stream? fixedControl = null, Action<Packet>? sent = null)
    {
        void Observe(Packet packet, double delay)
        {
            bool input = packet.Kind is "input" or "input-v2";
            if (input) Interlocked.Increment(ref _inputPackets);
            metrics.Add(input ? "input_queue" : "control_queue", delay);
        }

        await foreach (var packet in queue.ReadAllAsync(cancellation, Observe))
        {
            if (fixedControl is not null && !client.SupportsControlFallback)
                await Wire.Write(fixedControl, packet, cancellation);
            else
                await client.WriteControl(packet, cancellation);
            sent?.Invoke(packet);
        }
    }
}
