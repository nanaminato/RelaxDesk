using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Mobile.Media;

public interface IResumableDownloadStore : IDownloadStore
{
    void Recover(IReadOnlySet<Guid> active);
    // Read-only. Return null if the matching unpublished entry cannot be measured.
    long? PendingLength(Guid id, int index);
    void Discard(Guid id);
    void CreateDirectory(string relative);
    // A reopened stream contains only the unpublished prefix of this job/entry.
    IPendingDownload Open(Guid id, int index, string relative, long length);
}

public sealed partial class FileTransferManager
{
    void RestoreDownloadProgress(IResumableDownloadStore storage)
    {
        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (!job.Download || !job.Durable || job.State != TransferState.Paused ||
                job.FinishedBytes < 0 || job.FinishedBytes >= job.Length) continue;

            // The journal is throttled and can be either ahead of or behind the file.
            // This corrects the display only. ReadPrefix still verifies the bytes on resume.
            if (storage.PendingLength(job.Id, job.NextEntry) is long bytes &&
                bytes is >= 0 and <= TransferLimits.MaximumFileBytes && bytes <= job.Length - job.FinishedBytes)
                jobs[i] = job with { Confirmed = job.FinishedBytes + bytes, Speed = 0 };
        }
    }

    string Manifest(Guid id) => Path.Combine(Path.GetDirectoryName(journal)!, id.ToString("N") + ".manifest");

    public async Task EnqueueDownloadsAsync(DownloadSelection selection, IEnumerable<int> selected, CancellationToken ct)
    {
        var client = selection.Owner;
        if (!client.SupportsClipboardDownload)
        {
            EnqueueDownloads(selection, selected);
            return;
        }
        if (downloads is not IResumableDownloadStore) throw new TransferRejectedException("resume-unavailable");
        var indices = selected.Distinct().ToArray();
        if (indices.Length == 0) return;
        if (indices.Length > MaximumJobs) throw new TransferRejectedException("busy");
        BeginMetadata(client);
        var batch = new List<TransferJob>();
        try
        {
            foreach (int index in indices)
            {
                lock (sync) RequireDownload(client);
                var selectedRoot = selection.Files[index];
                var job = new TransferJob(Guid.NewGuid(), "", "", Path.GetFileName(selectedRoot.Path),
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Download: true, Durable: true,
                    Folder: selectedRoot.Directory) { FromBrowser = selection.FromBrowser, FromSendTo = selection.FromSendTo };
                batch.Add(job);
                var tree = await client.PinDownload(selectedRoot, job.Credential, ct, selection.FromBrowser);
                using (var file = new FileStream(Manifest(job.Id), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, tree, TransferJson.Default.TransferEntryArray);
                    file.Flush(true);
                }
                batch[^1] = job with { Length = tree.Sum(item => item.Length) };
            }
            lock (sync)
            {
                ct.ThrowIfCancellationRequested();
                RequireDownload(client);
                AddJobs(batch.Select(job => job with { Host = host! }).ToArray());
            }
        }
        catch
        {
            foreach (var item in batch)
            {
                File.Delete(Manifest(item.Id));
                await Release(client, item.Credential);
            }
            throw;
        }
        finally { EndMetadata(); }
    }

    static async Task Release(FileTransferClient client, string credential)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ReleaseDownload(credential, deadline.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
        { } // Unreachable owners are pruned by the Host.
    }

    void CleanupDownload(TransferJob job)
    {
        if (channel is { Active: true } client && host == job.Host && downloadGrant?.Invoke() == true) _ = Release(client, job.Credential);
        try
        {
            File.Delete(Manifest(job.Id));
            (downloads as IResumableDownloadStore)?.Discard(job.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    async Task<SavedDownload?> ReceiveTree(TransferJob job, FileTransferClient client, CancellationToken ct)
    {
        if (job.FromBrowser && !client.SupportsTransferBrowse) throw new TransferRejectedException("access-denied");
        if (downloads is not IResumableDownloadStore store || !client.SupportsClipboardDownload)
            throw new TransferRejectedException("resume-unavailable");
        var entries = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(Manifest(job.Id), ct),
            TransferJson.Default.TransferEntryArray) ?? throw new InvalidDataException();
        var completed = job.FinishedBytes;
        SavedDownload? saved = null;
        void Authorize()
        {
            ct.ThrowIfCancellationRequested();
            lock (sync) RequireDownload(client);
        }

        for (int index = job.NextEntry; index < entries.Length; index++)
        {
            Authorize();
            var entry = entries[index];
            if (entry.Directory) store.CreateDirectory(entry.Path);
            else
            {
                await using var sink = new Incoming(store.Open(job.Id, index, entry.Path, entry.Length), entry.Length, Authorize);
                var checkpoint = await sink.ReadPrefix(job.Credential, ct);
                try
                {
                    await client.Download(entry.Path, length => length == entry.Length ? sink :
                        throw new TransferRejectedException("source-changed"), ct, progress: Track(job.Id, completed),
                        checkpoint: checkpoint);
                }
                finally
                {
                    // Pause can fall between the periodic progress notifications.
                    lock (sync)
                    {
                        int position = jobs.FindIndex(item => item.Id == job.Id);
                        jobs[position] = jobs[position] with { Confirmed = completed + sink.Received };
                    }
                }
                saved = sink.Saved ?? throw new IOException("Download not published");
                completed += entry.Length;
            }
            lock (sync)
            {
                int i = jobs.FindIndex(item => item.Id == job.Id);
                jobs[i] = jobs[i] with { NextEntry = index + 1, FinishedBytes = completed, Confirmed = completed,
                    LocalUri = job.Folder ? null : saved?.Uri };
                Save();
                if (index + 1 < entries.Length && jobs.Any(other => other.Id != job.Id &&
                    other.Host == host && other.State is TransferState.Queued or TransferState.Waiting))
                    return null;
            }
        }
        return job.Folder ? new(job.Path, "") : saved ?? new(job.Path, job.LocalUri!);
    }
}
