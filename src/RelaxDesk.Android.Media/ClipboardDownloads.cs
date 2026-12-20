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
    // Dispose discards the unpublished object, including on failed publication.
    SavedDownload Publish();
}

public sealed class DownloadSelection
{
    internal FileTransferClient Owner { get; }
    public IReadOnlyList<TransferEntry> Files { get; }
    public int FolderCount { get; }

    internal DownloadSelection(FileTransferClient owner, TransferEntry[] entries)
    {
        Owner = owner;
        Files = Array.AsReadOnly(entries.Where(e => !e.Directory).ToArray());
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

    public async Task<DownloadSelection> Preview(FileTransferClient client, CancellationToken ct)
    {
        lock (sync)
        {
            RequireDownload(client);
            previewing++;
        }
        try
        {
            var offer = await client.LatestClipboardOffer(ct, waitForChannel: true);
            TransferEntry[] entries = offer == null ? [] : await client.ListClipboardOffer(offer, ct);
            ct.ThrowIfCancellationRequested();
            lock (sync) RequireDownload(client);
            return new(client, entries);
        }
        finally { lock (sync) previewing--; }
    }

    public void EnqueueDownloads(DownloadSelection selection, IEnumerable<int> selected)
    {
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
                if (!job.Download || !job.Pending || job.State == TransferState.Cancelling) continue;
                jobs[i] = job with { State = TransferState.Failed, Reason = reason, Speed = 0, OfferPath = null };
                if (job.Id == running) slice?.Cancel();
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

        public ValueTask DisposeAsync()
        {
            hash.Dispose();
            pending.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
