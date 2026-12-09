using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

// Readers wait for their requested range. The range touching EOF stays
// unavailable until the existing transfer sink verifies the final SHA-256.
internal sealed class ClipboardReadSpool(long length)
{
    readonly object _sync = new();
    SafeFileHandle? _handle;
    long _received;
    bool _complete;
    Exception? _failure;

    internal IIncomingTransferFile Attach(IncomingTransferFile sink)
    {
        lock (_sync)
        {
            if (_failure is not null) throw new IOException("Clipboard transfer was cancelled", _failure);
            _handle = sink.DuplicateReader();
        }
        return new Sink(this, sink);
    }

    internal int Read(long offset, byte[] buffer, int count)
    {
        int size = (int)Math.Min(count, Math.Max(0, length - offset));
        lock (_sync)
        {
            while (_failure is null && !_complete && (size == 0 || offset + size > _received || offset + size == length))
                Monitor.Wait(_sync);
            if (_failure is not null) throw new IOException("Clipboard transfer did not complete", _failure);
            if (size == 0) return 0;
            int total = 0;
            while (total < size)
            {
                int read = RandomAccess.Read(_handle!, buffer.AsSpan(total, size - total), offset + total);
                if (read == 0) throw new IOException("Clipboard spool ended unexpectedly");
                total += read;
            }
            return total;
        }
    }

    internal void Finish(Exception? error = null)
    {
        lock (_sync)
        {
            if (error is not null)
            {
                _failure = error;
                _handle?.Dispose();
            }
            _complete = true;
            Monitor.PulseAll(_sync);
        }
    }

    sealed class Sink(ClipboardReadSpool spool, IncomingTransferFile sink) : IIncomingTransferFile
    {
        public async Task Write(long offset, byte[] data, CancellationToken ct)
        {
            await sink.Write(offset, data, ct).ConfigureAwait(false);
            lock (spool._sync)
            {
                spool._received = offset + data.Length;
                Monitor.PulseAll(spool._sync);
            }
        }
        public Task Commit(string hash, CancellationToken ct) => sink.Commit(hash, ct);
        public ValueTask DisposeAsync() => sink.DisposeAsync();
    }
}
