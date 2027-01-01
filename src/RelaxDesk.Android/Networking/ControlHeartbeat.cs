using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Mobile;

// Runs only for the lifetime of an approved foreground session. The caller
// supplies the serialized control writer (including shared sequence ordering);
// neither video frames nor Surface callbacks drive this timer.
internal static class ControlHeartbeat
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan BackgroundInterval = TimeSpan.FromSeconds(3);
    internal static TimeSpan Cadence(bool background, bool fastSampling) =>
        background ? BackgroundInterval : fastSampling ? TimeSpan.FromSeconds(1) : Interval;
    static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(8);

    // A plain heartbeat has no user input and does not trigger another probe.
    // Its pong is intentionally excluded from latency and network-health samples.
    internal static async Task ProbeOnce(long sequence, TimeSpan delay, Func<long, bool> pending,
        Action<Packet> enqueue, CancellationToken stop)
    {
        try { await Task.Delay(delay, stop).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        if (!stop.IsCancellationRequested && pending(sequence))
            enqueue(new Packet("ping-v2", Sequence: -sequence));
    }

    internal static async Task Run(Func<CancellationToken, Task> sendPing, CancellationToken stop, Func<bool>? isBackground = null,
        Func<bool>? fastSampling = null)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(Cadence(isBackground?.Invoke() == true, fastSampling?.Invoke() == true), stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
            write.CancelAfter(SendTimeout);
            try { await sendPing(write.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (!stop.IsCancellationRequested)
            {
                throw new IOException("Timed out writing the Android control heartbeat", error);
            }
        }
    }
}
