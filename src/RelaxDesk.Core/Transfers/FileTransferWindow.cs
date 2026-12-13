using System.Diagnostics;

namespace RelaxDesk.Core.Transfers;

// One operation on an ordered stream. Keep only cumulative offsets, never file data.
// Both senders use the same acknowledgement cadence and congestion response.
public sealed class FileTransferWindow
{
    public const int Batch = 4, MaxChunks = 16;
    readonly Queue<(long Offset, long Timestamp)> pending = new();
    int batches = 2, chunks, healthy;
    double baseline = double.PositiveInfinity;

    public static bool NeedsAck(int chunks, bool final) =>
        final || chunks % Batch == 0;

    public bool Full => pending.Count >= batches;
    public bool Pending => pending.Count > 0;

    public void Sent(long offset, bool final)
    {
        if (Full) throw new InvalidOperationException("File window exhausted");
        if (NeedsAck(++chunks, final)) pending.Enqueue((offset, Stopwatch.GetTimestamp()));
    }

    public void Confirm(TransferMessage message)
    {
        if (!pending.TryDequeue(out var expected) || message.Kind != "progress" || message.Offset != expected.Offset)
            throw new InvalidDataException("File acknowledgement offset mismatch");

        // Include time spent queued behind other batches. Reopen gradually as
        // the measured delay returns to the best observed on this operation.
        double elapsed = Stopwatch.GetElapsedTime(expected.Timestamp).TotalMilliseconds;
        baseline = Math.Min(baseline, elapsed);
        if (elapsed > baseline * 2 + 80)
        {
            batches = Math.Max(1, batches / 2);
            healthy = 0;
        }
        else if (++healthy >= 4)
        {
            batches = Math.Min(MaxChunks / Batch, batches + 1);
            healthy = 0;
        }
    }
}
