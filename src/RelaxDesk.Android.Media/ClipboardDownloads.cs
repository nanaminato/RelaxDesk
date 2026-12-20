using System.Security.Cryptography;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Mobile.Media;

public sealed record SavedDownload(string Name, string Uri);

public interface IDownloadStore
{
    IPendingDownload Create(string name, long length);
}

public interface IPendingDownload : IDisposable
{
    Stream Output { get; }
    // Legacy writers discard on dispose. Resumable writers keep the unpublished
    // row until Publish or an explicit Discard by the queue.
    SavedDownload Publish();
}

public sealed class DownloadSelection
{
    internal FileTransferClient Owner { get; }
    public IReadOnlyList<TransferEntry> Files { get; }
    public int FolderCount { get; }

    internal bool FromBrowser { get; }
    internal bool FromSendTo { get; init; }
    internal DownloadSelection(FileTransferClient owner, TransferEntry[] entries, bool fromBrowser = false)
    {
        Owner = owner;
        FromBrowser = fromBrowser;
        Files = Array.AsReadOnly(entries.Where(e => owner.SupportsClipboardDownload || !e.Directory).ToArray());
        FolderCount = entries.Length - Files.Count;
    }
}

public sealed partial class FileTransferManager
{
    public const int MaximumJobs = 64;
    readonly IDownloadStore? downloads;
    Func<bool>? downloadGrant;
    int previewing;

    void RequireDownload(FileTransferClient client)
    {
        if (downloads == null || channel != client || !client.Active || !client.SupportsClipboardFiles ||
            downloadGrant?.Invoke() != true)
            throw new TransferRejectedException("access-denied");
    }

    void BeginMetadata(FileTransferClient client)
    {
        lock (sync)
        {
            RequireDownload(client);
            previewing++;
            // The data stream is ordered. Drain the in-flight window and reopen
            // at the local checkpoint once the foreground operation has finished.
            if (jobs.Any(j => j.Id == running && j.Download && j.Durable)) slice?.Cancel();
        }
    }

    void EndMetadata()
    {
        lock (sync) { previewing--; Wake(); }
    }

    public async Task<DownloadSelection> Browse(FileTransferClient client, string directory, CancellationToken ct)
    {
        BeginMetadata(client);
        try
        {
            var entries = await client.Browse(directory, ct);
            ct.ThrowIfCancellationRequested();
            lock (sync) RequireDownload(client);
            return new(client, entries, fromBrowser: true);
        }
        finally { EndMetadata(); }
    }

    public async Task<DownloadSelection> Preview(FileTransferClient client, CancellationToken ct, string? sentOffer = null)
    {
        BeginMetadata(client);
        try
        {
            var offer = sentOffer ?? await client.LatestClipboardOffer(ct, waitForChannel: true);
            TransferEntry[] entries = offer == null ? [] : await client.ListClipboardOffer(offer, ct);
            ct.ThrowIfCancellationRequested();
            lock (sync) RequireDownload(client);
            return new(client, entries) { FromSendTo = sentOffer != null };
        }
        finally { EndMetadata(); }
    }

    public void EnqueueDownloads(DownloadSelection selection, IEnumerable<int> selected)
    {
        if (selection.Owner.SupportsClipboardDownload)
            throw new InvalidOperationException("Use EnqueueDownloadsAsync for protected manifests");
        lock (sync)
        {
            RequireDownload(selection.Owner);
            var batch = selected.Distinct().Select(index =>
            {
                var entry = selection.Files[index];
                string name = entry.Path[(entry.Path.IndexOf('/') + 1)..];
                return new TransferJob(Guid.NewGuid(), host!, "", name, "", Download: true,
                    Length: entry.Length) { OfferPath = entry.Path };
            }).ToArray();
            if (batch.Length == 0) return;
            AddJobs(batch);
        }
    }

    public void ExpireDownloads(FileTransferClient client, string reason = "expired")
    {
        lock (sync)
        {
            if (channel != client) return;
            downloadGrant = null;
            for (int i = 0; i < jobs.Count; i++)
            {
                var job = jobs[i];
                if (job.Host != host || !job.Download || job.State == TransferState.Cancelling) continue;
                if (!job.Pending && !(job.Durable && job.State == TransferState.Paused && reason == "access-denied")) continue;
                if (job.Durable && reason == "expired") continue;
                jobs[i] = job with { State = TransferState.Failed, Reason = reason, Speed = 0, OfferPath = null };
                if (job.Id == running) slice?.Cancel();
                else if (job.Durable) CleanupDownload(job);
                Interlocked.Increment(ref revision);
            }
        }
    }

    async Task<SavedDownload> Receive(TransferJob job, FileTransferClient client, CancellationToken token)
    {
        lock (sync) RequireDownload(client);
        Incoming? sink = null;
        await client.Download(job.OfferPath!, length =>
        {
            token.ThrowIfCancellationRequested();
            lock (sync) RequireDownload(client);
            if (length != job.Length) throw new TransferRejectedException("source-changed");
            return sink = new Incoming(downloads!.Create(job.Path, length), length, () =>
            {
                lock (sync) RequireDownload(client);
            });
        }, token, progress: Track(job.Id));
        return sink?.Saved ?? throw new IOException("Download was not published");
    }

    sealed class Incoming(IPendingDownload pending, long length, Action authorize) : IIncomingTransferFile
    {
        readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received;
        public SavedDownload? Saved { get; private set; }
        public long Received => received;

        public async Task<ClipboardCheckpoint> ReadPrefix(string token, CancellationToken ct)
        {
            Stream stream = pending.Output;
            if (!stream.CanSeek || !stream.CanRead || stream.Length > length)
                throw new TransferRejectedException("source-changed");
            stream.Position = 0;
            if (stream.Length == 0) return new(token, 0, Convert.ToHexString(hash.GetCurrentHash()));
            var buffer = new byte[TransferLimits.ChunkBytes];
            int size;
            while ((size = await stream.ReadAsync(buffer, ct)) > 0)
            {
                hash.AppendData(buffer, 0, size);
                received += size;
            }
            return new(token, received, Convert.ToHexString(hash.GetCurrentHash()));
        }

        public async Task Write(long offset, byte[] data, CancellationToken ct)
        {
            TransferLimits.ValidateChunk(length, received, offset, data.Length);
            await pending.Output.WriteAsync(data, ct);
            hash.AppendData(data);
            received += data.Length;
        }

        public async Task Commit(string expectedHash, CancellationToken ct)
        {
            if (received != length || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                    Convert.FromHexString(expectedHash)))
                throw new TransferRejectedException("invalid-data");
            await pending.Output.FlushAsync(ct);
            ct.ThrowIfCancellationRequested();
            authorize();
            Saved = pending.Publish();
        }

        bool disposed;
        public ValueTask DisposeAsync()
        {
            if (disposed) return ValueTask.CompletedTask;
            disposed = true;
            hash.Dispose();
            pending.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
