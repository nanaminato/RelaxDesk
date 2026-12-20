using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Mobile.Media;

public enum UploadState { Queued, Running, Waiting, Paused, Cancelling, Cancelled, Completed, Failed }

public sealed record UploadJob(Guid Id, string Host, string Source, string Path, string Credential,
    UploadState State = UploadState.Queued, string Reason = "", long Length = -1, string? Hash = null,
    long Confirmed = 0, bool Durable = false, double Speed = 0)
{
    public bool Pending => State is UploadState.Queued or UploadState.Running or UploadState.Waiting or UploadState.Cancelling;
    public override string ToString() => $"{Id:N} {State} {Confirmed}/{Length}";
}

[JsonSerializable(typeof(UploadJob[]))]
internal sealed partial class UploadJson : JsonSerializerContext;

public interface IUploadSources
{
    Task<UploadSource> Open(UploadJob job, CancellationToken token);
    void Release(UploadJob job, bool releaseGrant);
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
public sealed class FileTransferManager
{
    readonly Lock sync = new();
    readonly string journal;
    readonly IUploadSources sources;
    readonly List<UploadJob> jobs;
    readonly HashSet<Guid> verified = [];
    FileTransferClient? channel;
    string? host;
    Guid running;
    CancellationTokenSource? slice;
    bool pumping;
    long revision;
    public long Revision => Interlocked.Read(ref revision);
    public UploadJob[] Snapshot() { lock (sync) return jobs.ToArray(); }

    public FileTransferManager(string directory, IUploadSources sources)
    {
        this.sources = sources;
        Directory.CreateDirectory(directory);
        journal = System.IO.Path.Combine(directory, "uploads.json");
        jobs = File.Exists(journal)
            ? (JsonSerializer.Deserialize(File.ReadAllBytes(journal), UploadJson.Default.UploadJobArray)
                ?? throw new InvalidDataException()).ToList() : [];
        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (job.State is UploadState.Running or UploadState.Queued or UploadState.Waiting)
                jobs[i] = job with { State = UploadState.Paused, Reason = "restart", Speed = 0 };
        }
    }

    void Save()
    {
        using (var stream = new FileStream(journal + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, jobs.ToArray(), UploadJson.Default.UploadJobArray);
            stream.Flush(true);
        }
        File.Move(journal + ".tmp", journal, true);
        Interlocked.Increment(ref revision);
    }

    public Guid Enqueue(string identity, string source, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        var job = new UploadJob(Guid.NewGuid(), identity, source, TransferPaths.Relative(name),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        lock (sync)
        {
            jobs.RemoveAll(j => j.State is UploadState.Completed or UploadState.Cancelled);
            if (jobs.Count >= 64) throw new TransferRejectedException("busy");
            jobs.Add(job);
            try { Save(); } catch { jobs.Remove(job); throw; }
            Wake();
        }
        return job.Id;
    }

    public void Attach(string identity, FileTransferClient client)
    {
        lock (sync)
        {
            for (int i = 0; i < jobs.Count; i++)
                if (jobs[i].Host == identity && jobs[i].State == UploadState.Cancelling)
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
            channel = null;
            verified.Clear();
            if (revoked)
                foreach (var item in jobs.Where(j => j.Host == host && j.Pending && j.State != UploadState.Cancelling).ToArray())
                    Pause(item.Id, "access-denied");
            slice?.Cancel();
        }
    }

    public void Pause(Guid id, string reason = "user") => Command(id, UploadState.Paused, reason);
    public void Resume(Guid id) => Command(id, UploadState.Queued, "");
    public void Cancel(Guid id) => Command(id, UploadState.Cancelling, "");

    void Command(Guid id, UploadState state, string reason)
    {
        lock (sync)
        {
            int i = jobs.FindIndex(j => j.Id == id);
            if (i < 0) return;
            var job = jobs[i];
            if (job.State is UploadState.Completed or UploadState.Cancelled or UploadState.Cancelling) return;
            if (state == UploadState.Queued && job.State is not (UploadState.Paused or UploadState.Failed)) return;
            if (state == UploadState.Paused && !job.Pending) return;
            if (state == UploadState.Cancelling && !job.Durable && running != id) state = UploadState.Cancelled;
            jobs[i] = job with { State = state, Reason = reason, Speed = 0 };
            try { Save(); } catch { jobs[i] = job; throw; }
            verified.Remove(id);
            if (running == id) slice?.Cancel();
            if (state == UploadState.Cancelled || state == UploadState.Cancelling && running != id) Cleanup(jobs[i]);
            Wake();
        }
    }

    void Cleanup(UploadJob job)
    {
        verified.Remove(job.Id);
        try { sources.Release(job, !jobs.Any(j => j.Id != job.Id && j.Source == job.Source &&
            j.State is not (UploadState.Completed or UploadState.Cancelled or UploadState.Cancelling))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    void Wake()
    {
        if (pumping || channel is not { Active: true }) return;
        pumping = true;
        _ = Task.Run(Pump);
    }

    async Task Pump()
    {
        while (true)
        {
            UploadJob job;
            FileTransferClient client;
            CancellationToken token;
            lock (sync)
            {
                int i = jobs.FindIndex(j => j.Host == host && j.State == UploadState.Cancelling && j.Reason != "retry-cancel");
                if (i < 0) i = jobs.FindIndex(j => j.Host == host && j.State is UploadState.Queued or UploadState.Waiting);
                if (i < 0 || channel is not { Active: true } connected) { pumping = false; return; }
                client = connected;
                job = jobs[i];
                if (job.State != UploadState.Cancelling)
                    job = jobs[i] = job with { State = UploadState.Running, Reason = "", Speed = 0 };
                running = job.Id;
                slice = new();
                token = slice.Token;
                Interlocked.Increment(ref revision);
            }

            UploadState result = UploadState.Completed;
            string reason = "";
            try
            {
                if (job.State == UploadState.Cancelling)
                {
                    if (!job.Durable || !await client.CancelUpload(job.Id, job.Credential, token))
                        result = UploadState.Cancelled;
                }
                else if (!await Send(job, client, token)) result = UploadState.Queued;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                bool lost = !client.Active || token.IsCancellationRequested;
                result = lost ? UploadState.Waiting : UploadState.Failed;
                reason = lost ? "network" : error is TransferRejectedException rejected ? rejected.Code : "file-io";
                if (reason == "cancelled") result = UploadState.Cancelled;
            }
            lock (sync)
            {
                int i = jobs.FindIndex(j => j.Id == job.Id);
                var latest = jobs[i];
                // Once the Host reports atomic commit, a late cancel cannot undo it.
                if (result is not (UploadState.Completed or UploadState.Cancelled))
                {
                    if (latest.State == UploadState.Cancelling)
                    {
                        result = latest.Durable ? UploadState.Cancelling : UploadState.Cancelled;
                        reason = job.State == UploadState.Cancelling && channel == client ? "retry-cancel" : "";
                    }
                    else if (latest.State is UploadState.Paused or UploadState.Queued)
                        (result, reason) = (latest.State, latest.Reason);
                }
                jobs.RemoveAt(i);
                var final = latest with { State = result, Reason = reason, Speed = 0,
                    Confirmed = result == UploadState.Completed ? latest.Length : latest.Confirmed };
                jobs.Add(final);
                slice!.Dispose();
                slice = null;
                running = default;
                if (result is UploadState.Completed or UploadState.Cancelled or UploadState.Cancelling) Cleanup(final);
                try { Save(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { pumping = false; return; }
            }
        }
    }

    async Task<bool> Send(UploadJob job, FileTransferClient client, CancellationToken token)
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

        long lastSaved = Environment.TickCount64;
        void Progress(TransferProgress p)
        {
            lock (sync)
            {
                int i = jobs.FindIndex(j => j.Id == job.Id);
                jobs[i] = jobs[i] with { Confirmed = p.Completed, Speed = p.BytesPerSecond };
                Interlocked.Increment(ref revision);
                if (Environment.TickCount64 - lastSaved < 1000) return;
                Save();
                lastSaved = Environment.TickCount64;
            }
        }
        bool Yield()
        {
            lock (sync) return jobs.Any(j => j.Host == host && j.Id != job.Id &&
                (j.State == UploadState.Cancelling && j.Reason != "retry-cancel" ||
                 j.State is UploadState.Queued or UploadState.Waiting));
        }
        bool Urgent()
        {
            lock (sync) return jobs.Any(j => j.Host == host && j.Id != job.Id &&
                j.State == UploadState.Cancelling && j.Reason != "retry-cancel");
        }
        var ticket = client.SupportsDurableUpload ? new DurableUpload(job.Id, job.Credential, hash!, Yield, Urgent) : null;
        await client.Upload(job.Path, stream, false, token, progress: Progress, durable: ticket);
        return ticket?.Yielded != true;
    }
}
