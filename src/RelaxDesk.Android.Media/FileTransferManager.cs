using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Mobile.Media;

public enum TransferState { Queued, Running, Waiting, Paused, Cancelling, Cancelled, Completed, Failed }

public sealed record TransferJob(Guid Id, string Host, string Source, string Path, string Credential,
    TransferState State = TransferState.Queued, string Reason = "", long Length = -1, string? Hash = null,
    long Confirmed = 0, bool Durable = false, double Speed = 0, bool Download = false, string? LocalUri = null,
    bool Folder = false, int NextEntry = 0, long FinishedBytes = 0)
{
    public bool FromBrowser { get; init; }
    public bool FromSendTo { get; init; }
    // The host's copied-file reference is valid only on the original connection.
    [JsonIgnore] public string? OfferPath { get; init; }
    public bool Pending => State is TransferState.Queued or TransferState.Running or TransferState.Waiting or TransferState.Cancelling;
    public override string ToString() => $"{Id:N} {State} {Confirmed}/{Length}";
}

[JsonSerializable(typeof(TransferJob[]))]
[JsonSerializable(typeof(TransferEntry[]))]
internal sealed partial class TransferJson : JsonSerializerContext;

public interface IUploadSources
{
    Task<UploadSource> Open(TransferJob job, CancellationToken token);
    void Release(TransferJob job, bool releaseGrant);
}

public sealed class UploadSource(Stream stream, IDisposable? owner = null) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;
    public async ValueTask DisposeAsync()
    {
        try { await Stream.DisposeAsync(); }
        finally { owner?.Dispose(); }
    }
}

// One pump per private journal. Only a single operation can own the ordered file stream.
// Commands are recorded before signalling the worker, including when no connection exists.
public sealed partial class FileTransferManager
{
    readonly Lock sync = new();
    readonly string journal;
    readonly IUploadSources sources;
    readonly List<TransferJob> jobs;
    readonly HashSet<Guid> verified = [];
    FileTransferClient? channel;
    string? host;
    Guid running;
    CancellationTokenSource? slice;
    bool pumping;
    long revision;
    public long Revision => Interlocked.Read(ref revision);
    public TransferJob[] Snapshot() { lock (sync) return jobs.ToArray(); }

    public FileTransferManager(string directory, IUploadSources sources, IDownloadStore? downloads = null)
    {
        this.sources = sources;
        this.downloads = downloads;
        Directory.CreateDirectory(directory);
        journal = System.IO.Path.Combine(directory, "uploads.json");
        jobs = File.Exists(journal)
            ? (JsonSerializer.Deserialize(File.ReadAllBytes(journal), TransferJson.Default.TransferJobArray)
                ?? throw new InvalidDataException()).ToList() : [];
        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (job.Download && job.State == TransferState.Cancelling)
                jobs[i] = job with { State = TransferState.Cancelled, Speed = 0 };
            else if (job.Download && !job.Durable && job.Pending)
                jobs[i] = job with { State = TransferState.Failed, Reason = "expired", Speed = 0 };
            else if (job.State is TransferState.Running or TransferState.Queued or TransferState.Waiting)
                jobs[i] = job with { State = TransferState.Paused, Reason = "restart", Speed = 0 };
        }
        if (downloads is IResumableDownloadStore storage)
        {
            storage.Recover(jobs.Where(j => j.Download && j.Durable &&
                j.State is not (TransferState.Cancelled or TransferState.Completed)).Select(j => j.Id).ToHashSet());
            RestoreDownloadProgress(storage);
        }
        foreach (string file in Directory.EnumerateFiles(directory, "*.manifest"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) &&
                !jobs.Any(j => j.Id == id && j.Download && j.Durable && j.State is not (TransferState.Completed or TransferState.Cancelled)))
                File.Delete(file);
    }

    void Save()
    {
        using (var stream = new FileStream(journal + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, jobs.ToArray(), TransferJson.Default.TransferJobArray);
            stream.Flush(true);
        }
        File.Move(journal + ".tmp", journal, true);
        Interlocked.Increment(ref revision);
    }

    public Guid Enqueue(string identity, string source, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        var job = new TransferJob(Guid.NewGuid(), identity, source, TransferPaths.Relative(name),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        lock (sync)
        {
            AddJobs([job]);
        }
        return job.Id;
    }

    void AddJobs(TransferJob[] batch)
    {
        int excess = jobs.Count + batch.Length - MaximumJobs;
        var removable = jobs.Where(j => j.Id != running && (j.State is TransferState.Completed or TransferState.Cancelled ||
            j.Download && j.State == TransferState.Failed)).Take(Math.Max(0, excess)).ToArray();
        if (removable.Length < excess) throw new TransferRejectedException("busy");
        foreach (var old in removable) jobs.Remove(old);
        jobs.AddRange(batch);
        try { Save(); }
        catch
        {
            jobs.RemoveRange(jobs.Count - batch.Length, batch.Length);
            jobs.AddRange(removable);
            throw;
        }
        foreach (var old in removable.Where(j => j.Download && j.Durable)) Cleanup(old);
        Wake();
    }

    public void Attach(string identity, FileTransferClient client, Func<bool>? allowDownload = null)
    {
        lock (sync)
        {
            if (channel != null && channel != client) Detach(channel);
            downloadGrant = allowDownload;
            for (int i = 0; i < jobs.Count; i++)
                if (jobs[i].Host == identity && jobs[i].State == TransferState.Cancelling)
                    jobs[i] = jobs[i] with { Reason = "" };
            host = identity;
            channel = client;
            Wake();
        }
    }

    public void Detach(FileTransferClient client, bool revoked = false)
    {
        lock (sync)
        {
            if (channel != client) return;
            ExpireDownloads(client, revoked ? "access-denied" : "expired");
            channel = null;
            downloadGrant = null;
            verified.Clear();
            if (revoked)
                foreach (var item in jobs.Where(j => j.Host == host && j.Pending && j.State != TransferState.Cancelling).ToArray())
                    Pause(item.Id, "access-denied");
            slice?.Cancel();
        }
    }

    public void Pause(Guid id, string reason = "user") => Command(id, TransferState.Paused, reason);
    public void Resume(Guid id) => Command(id, TransferState.Queued, "");
    public void Cancel(Guid id) => Command(id, TransferState.Cancelling, "");

    void Command(Guid id, TransferState state, string reason)
    {
        lock (sync)
        {
            int i = jobs.FindIndex(j => j.Id == id);
            if (i < 0) return;
            var job = jobs[i];
            if (job.Download && !job.Durable && (state != TransferState.Cancelling || !job.Pending)) return;
            if (job.Download && job.Durable && state == TransferState.Queued &&
                job.Reason is "resume-unavailable" or "source-changed" or "access-denied" or "invalid-data") return;
            if (job.State is TransferState.Completed or TransferState.Cancelled or TransferState.Cancelling) return;
            if (state == TransferState.Queued && job.State is not (TransferState.Paused or TransferState.Failed)) return;
            if (state == TransferState.Paused && !job.Pending) return;
            if (state == TransferState.Cancelling && (!job.Durable || job.Download) && running != id) state = TransferState.Cancelled;
            jobs[i] = job with { State = state, Reason = reason, Speed = 0,
                OfferPath = state == TransferState.Cancelled ? null : job.OfferPath };
            try { Save(); } catch { jobs[i] = job; throw; }
            verified.Remove(id);
            if (running == id) slice?.Cancel();
            if (state == TransferState.Cancelled || state == TransferState.Cancelling && running != id) Cleanup(jobs[i]);
            Wake();
        }
    }

    void Cleanup(TransferJob job)
    {
        if (job.Download)
        {
            if (job.Durable) CleanupDownload(job);
            return;
        }
        verified.Remove(job.Id);
        try { sources.Release(job, !jobs.Any(j => j.Id != job.Id && j.Source == job.Source &&
            j.State is not (TransferState.Completed or TransferState.Cancelled or TransferState.Cancelling))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    void Wake()
    {
        if (pumping || previewing > 0 || channel is not { Active: true }) return;
        pumping = true;
        _ = Task.Run(Pump);
    }

    async Task Pump()
    {
        while (true)
        {
            TransferJob job;
            FileTransferClient client;
            CancellationToken token;
            lock (sync)
            {
                int i = jobs.FindIndex(j => j.Host == host && j.State == TransferState.Cancelling && j.Reason != "retry-cancel");
                if (i < 0) i = jobs.FindIndex(j => j.Host == host && j.State is TransferState.Queued or TransferState.Waiting);
                if (previewing > 0 || i < 0 || channel is not { Active: true } connected) { pumping = false; return; }
                client = connected;
                job = jobs[i];
                if (job.State != TransferState.Cancelling)
                    job = jobs[i] = job with { State = TransferState.Running, Reason = "", Speed = 0 };
                running = job.Id;
                slice = new();
                token = slice.Token;
                Interlocked.Increment(ref revision);
            }

            TransferState result = TransferState.Completed;
            string reason = "";
            SavedDownload? saved = null;
            try
            {
                if (job.Download && job.Durable)
                {
                    saved = await ReceiveTree(job, client, token);
                    if (saved == null) result = TransferState.Queued;
                }
                else if (job.Download) saved = await Receive(job, client, token);
                else if (job.State == TransferState.Cancelling)
                {
                    if (!job.Durable || !await client.CancelUpload(job.Id, job.Credential, token))
                        result = TransferState.Cancelled;
                }
                else if (!await Send(job, client, token)) result = TransferState.Queued;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                bool lost = !client.Active || token.IsCancellationRequested;
                result = lost ? TransferState.Waiting : TransferState.Failed;
                reason = lost ? "network" : error is TransferRejectedException rejected ? rejected.Code : "file-io";
                if (job.Download && job.Durable && lost && client.Active) (result, reason) = (TransferState.Queued, "");
                if (job.Download && !job.Durable && lost) (result, reason) = (TransferState.Failed, "expired");
                if (reason == "cancelled") result = TransferState.Cancelled;
            }
            lock (sync)
            {
                int i = jobs.FindIndex(j => j.Id == job.Id);
                var latest = jobs[i];
                // A late cancel cannot undo a completed commit on either endpoint.
                if (result is not (TransferState.Completed or TransferState.Cancelled))
                {
                    if (latest.State == TransferState.Cancelling)
                    {
                        result = latest.Durable && !latest.Download ? TransferState.Cancelling : TransferState.Cancelled;
                        reason = job.State == TransferState.Cancelling && channel == client ? "retry-cancel" : "";
                    }
                    else if (latest.State is TransferState.Paused or TransferState.Queued or TransferState.Failed)
                        (result, reason) = (latest.State, latest.Reason);
                }
                jobs.RemoveAt(i);
                var final = latest with { State = result, Reason = reason, Speed = 0,
                    OfferPath = null, LocalUri = latest.Folder ? null : saved?.Uri, Path = saved?.Name ?? latest.Path,
                    Confirmed = result == TransferState.Completed ? latest.Length : latest.Confirmed };
                jobs.Add(final);
                if (!client.Active) ExpireDownloads(client);
                slice!.Dispose();
                slice = null;
                running = default;
                try { Save(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { pumping = false; return; }
                if (result is TransferState.Completed or TransferState.Cancelled or TransferState.Cancelling ||
                    final.Download && final.State == TransferState.Failed &&
                    reason is "resume-unavailable" or "source-changed" or "access-denied" or "invalid-data") Cleanup(final);
            }
        }
    }

    Action<TransferProgress> Track(Guid id, long baseline = 0)
    {
        long lastSaved = Environment.TickCount64;
        return p =>
        {
            lock (sync)
            {
                int i = jobs.FindIndex(j => j.Id == id);
                jobs[i] = jobs[i] with { Confirmed = baseline + p.Completed, Speed = p.BytesPerSecond };
                Interlocked.Increment(ref revision);
                if (jobs[i].Download && !jobs[i].Durable || Environment.TickCount64 - lastSaved < 1000) return;
                Save();
                lastSaved = Environment.TickCount64;
            }
        };
    }

    async Task<bool> Send(TransferJob job, FileTransferClient client, CancellationToken token)
    {
        if (job.Durable && !client.SupportsDurableUpload) throw new TransferRejectedException("resume-unavailable");
        await using var source = await sources.Open(job, token);
        Stream stream = source.Stream;
        long length = stream.Length;
        if (length is < 0 or > TransferLimits.MaximumFileBytes) throw new InvalidDataException();
        if (job.Length >= 0 && job.Length != length) throw new TransferRejectedException("source-changed");
        string? hash = job.Hash;
        bool check;
        lock (sync) check = !verified.Contains(job.Id);
        if (check)
        {
            stream.Position = 0;
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            if (hash != null && (hash != actual || job.Length != length)) throw new TransferRejectedException("source-changed");
            hash = actual;
        }
        stream.Position = 0;
        lock (sync)
        {
            token.ThrowIfCancellationRequested();
            int i = jobs.FindIndex(j => j.Id == job.Id);
            jobs[i] = jobs[i] with { Length = length, Hash = hash, Durable = client.SupportsDurableUpload };
            verified.Add(job.Id);
            Save();
        }

        bool Yield()
        {
            lock (sync) return jobs.Any(j => j.Host == host && j.Id != job.Id &&
                (j.State == TransferState.Cancelling && j.Reason != "retry-cancel" ||
                 j.State is TransferState.Queued or TransferState.Waiting));
        }
        bool Urgent()
        {
            lock (sync) return previewing > 0 || jobs.Any(j => j.Host == host && j.Id != job.Id &&
                j.State == TransferState.Cancelling && j.Reason != "retry-cancel");
        }
        var ticket = client.SupportsDurableUpload ? new DurableUpload(job.Id, job.Credential, hash!, Yield, Urgent) : null;
        await client.Upload(job.Path, stream, false, token, progress: Track(job.Id), durable: ticket);
        return ticket?.Yielded != true;
    }
}
