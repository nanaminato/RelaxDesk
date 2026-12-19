namespace RelaxDesk.Mobile;

// Runs only for the lifetime of an approved foreground session. The caller
// supplies the serialized control writer (including shared sequence ordering);
// neither video frames nor Surface callbacks drive this timer.
internal static class ControlHeartbeat
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan BackgroundInterval = TimeSpan.FromSeconds(3);
    static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(8);

    internal static async Task Run(Func<CancellationToken, Task> sendPing, CancellationToken stop, Func<bool>? isBackground = null)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(isBackground?.Invoke() == true ? BackgroundInterval : Interval, stop).ConfigureAwait(false);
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
