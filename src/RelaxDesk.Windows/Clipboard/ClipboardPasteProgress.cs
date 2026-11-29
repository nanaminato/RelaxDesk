namespace RelaxDesk.Windows;

public sealed class ClipboardPasteProgress(string name, long totalBytes)
{
    public enum Phase { Transferring, Verifying, Ready, Cancelled, Failed }
    public sealed record Snapshot(long Bytes, double BytesPerSecond, Phase State, bool Cancelling = false);

    readonly object sync = new();
    Snapshot snapshot = new(0, 0, Phase.Transferring);
    public string Name { get; } = name;
    public long TotalBytes { get; } = totalBytes;
    public Snapshot Current { get { lock (sync) return snapshot; } }

    public void Cancel()
    {
        lock (sync)
            if (snapshot.State == Phase.Transferring)
                snapshot = snapshot with { Cancelling = true };
    }

    internal void CheckCancellation()
    {
        if (Current.Cancelling) throw new RelaxDesk.Core.TransferRejectedException("cancelled");
    }

    internal void Report(long bytes, double speed)
    {
        lock (sync) snapshot = snapshot with { Bytes = bytes, BytesPerSecond = speed };
    }

    internal void Finish(Phase state)
    {
        lock (sync) snapshot = snapshot with { State = state, BytesPerSecond = 0 };
    }
}
