using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

// Readers wait for their requested range. The range touching EOF stays
// unavailable until the existing transfer sink verifies the final SHA-256.
internal sealed class ClipboardReadSpool(long length)
{
    readonly object sync = new();
    SafeFileHandle? handle;
    long received;
    bool complete;
    Exception? failure;

    internal IIncomingTransferFile Attach(IncomingTransferFile sink)
    {
        lock (sync)
        {
            if (failure is not null) throw new IOException("Clipboard transfer was cancelled", failure);
            handle = sink.DuplicateReader();
        }
        return new Sink(this, sink);
    }

    internal int Read(long offset, byte[] buffer, int count)
    {
        int size = (int)Math.Min(count, Math.Max(0, length - offset));
        lock (sync)
        {
            while (failure is null && !complete && (size == 0 || offset + size > received || offset + size == length))
                Monitor.Wait(sync);
            if (failure is not null) throw new IOException("Clipboard transfer did not complete", failure);
            if (size == 0) return 0;
            int total = 0;
            while (total < size)
            {
                int read = RandomAccess.Read(handle!, buffer.AsSpan(total, size - total), offset + total);
                if (read == 0) throw new IOException("Clipboard spool ended unexpectedly");
                total += read;
            }
            return total;
        }
    }

    internal void Finish(Exception? error = null)
    {
        lock (sync)
        {
            if (error is not null)
            {
                failure = error;
                handle?.Dispose();
            }
            complete = true;
            Monitor.PulseAll(sync);
        }
    }

    sealed class Sink(ClipboardReadSpool spool, IncomingTransferFile sink) : IIncomingTransferFile
    {
        public async Task Write(long offset, byte[] data, CancellationToken ct)
        {
            await sink.Write(offset, data, ct).ConfigureAwait(false);
            lock (spool.sync)
            {
                spool.received = offset + data.Length;
                Monitor.PulseAll(spool.sync);
            }
        }
        public Task Commit(string hash, CancellationToken ct) => sink.Commit(hash, ct);
        public ValueTask DisposeAsync() => sink.DisposeAsync();
    }
}
