using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Clipboard;

public sealed class ClipboardPasteProgress(string name, long totalBytes)
{
    public enum Phase { Transferring, Verifying, Ready, Cancelled, Failed, Paused }
    public sealed record Snapshot(long Bytes, double BytesPerSecond, Phase State, bool Cancelling = false);

    private readonly object _sync = new();
    private Snapshot _snapshot = new(0, 0, Phase.Transferring);
    public string Name { get; } = name;
    public long TotalBytes { get; } = totalBytes;
    public Snapshot Current { get { lock (_sync) return _snapshot; } }

    public void Cancel()
    {
        lock (_sync)
            if (_snapshot.State == Phase.Transferring)
                _snapshot = _snapshot with { Cancelling = true };
    }

    internal void CheckCancellation()
    {
        if (Current.Cancelling) throw new TransferRejectedException("cancelled");
    }

    internal void Report(long bytes, double speed)
    {
        lock (_sync) _snapshot = _snapshot with { Bytes = bytes, BytesPerSecond = speed };
    }

    internal void Finish(Phase state)
    {
        lock (_sync) _snapshot = _snapshot with { State = state, BytesPerSecond = 0 };
    }
}
