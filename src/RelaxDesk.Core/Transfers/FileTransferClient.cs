using System.Diagnostics;
using System.Security.Cryptography;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Transfers;

public interface IIncomingTransferFile : IAsyncDisposable
{
    Task Write(long offset, byte[] data, CancellationToken ct);
    Task Commit(string expectedHash, CancellationToken ct);
}
public interface IResumableIncomingTransferFile : IIncomingTransferFile
{
    long ReceivedBytes { get; }
    string PrefixHash { get; }
}
public sealed class TransferControl
{
    private int _paused;
    public bool Paused { get => Volatile.Read(ref _paused) != 0; set => Interlocked.Exchange(ref _paused, value ? 1 : 0); }
}
public sealed record TransferProgress(long Completed, long Total, double BytesPerSecond, double? RemainingSeconds);
public sealed class TransferRejectedException(string code) : IOException("File operation rejected: " + code)
{
    public string Code { get; } = code;
}

public sealed class DurableUpload(Guid id, string credential, string hash, Func<bool>? shouldYield = null, Func<bool>? urgent = null)
{
    public Guid Id { get; } = id;
    internal string Credential { get; } = credential;
    internal string Hash { get; } = hash;
    internal bool Urgent => urgent?.Invoke() == true;
    internal bool ShouldYield => shouldYield?.Invoke() == true;
    public bool Yielded { get; internal set; }
    public override string ToString() => $"Upload {Id:N}";
}

// Single operation per independent authenticated data channel. Peers acknowledge
// cumulative offsets across a bounded window on the ordered file stream.
public sealed partial class FileTransferClient : IAsyncDisposable
{
    private sealed class ChannelInterrupted(Exception cause) : IOException("File data transport interrupted", cause);

    private readonly Stream _data;
    private readonly SemaphoreSlim _operation = new(1);
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _sessionToken;
    private readonly Task _heartbeat;
    private long _rate; // Zero disables upload/download pacing; chunk and authorization bounds still apply.
    private long _linkRateCeiling; // Zero means no link-adaptive cap.
    public BandwidthCoordinator? Bandwidth { get; init; }
    public bool SupportsTransferBrowse { get; }
    public bool SupportsClipboardDownload { get; }
    public bool SupportsDurableUpload { get; }
    public bool SupportsResume { get; }
    public bool SupportsClipboardFiles{get;}
    public long UploadedBytes => Interlocked.Read(ref _uploadedBytes);
    public long DownloadedBytes => Interlocked.Read(ref _downloadedBytes);
    public long EffectiveRateLimitBytesPerSecond
    {
        get
        {
            long user = Interlocked.Read(ref _rate), link = Interlocked.Read(ref _linkRateCeiling);
            return user == 0 ? link : link == 0 ? user : Math.Min(user, link);
        }
    }

    private long _uploadedBytes, _downloadedBytes;
    private long _sent, _received;
    private int _disposed, _failed;
    public event Action? Closed;
    public event Action<IOException>? TransportInterrupted;
    public bool Active => Volatile.Read(ref _disposed) == 0 && !_lifetime.IsCancellationRequested;

    private void FailChannel(Exception error)
    {
        if (Interlocked.Exchange(ref _failed, 1) != 0) return;
        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        _data.Dispose();
        Closed?.Invoke();
        if (!_sessionToken.IsCancellationRequested && error is ChannelInterrupted interruption)
            TransportInterrupted?.Invoke(interruption);
    }
    public void RetireTransportForRecovery() => FailChannel(new ChannelInterrupted(new IOException("Host offered a replacement file channel")));
    public const long MinimumLinkRateBytesPerSecond = 1, MaximumRateBytesPerSecond = 1024L * 1024 * 1024;
    public FileTransferClient(Stream data, CancellationToken session, long maximumBytesPerSecond = 20 * 1024 * 1024, bool supportsResume = false,bool supportsClipboardFiles=false, bool supportsDurableUpload = false, bool supportsClipboardDownload = false, bool supportsTransferBrowse = false)
    {
        if (maximumBytesPerSecond != 0 && (maximumBytesPerSecond is < 64 * 1024 or > MaximumRateBytesPerSecond)) throw new ArgumentOutOfRangeException(nameof(maximumBytesPerSecond));
        _data = data; _rate = maximumBytesPerSecond; SupportsResume = supportsResume; _sessionToken = session; _lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
        SupportsClipboardFiles=supportsClipboardFiles;
        SupportsDurableUpload = supportsDurableUpload;
        SupportsClipboardDownload = supportsClipboardFiles && supportsClipboardDownload;
        SupportsTransferBrowse = SupportsClipboardDownload && supportsTransferBrowse;
        _heartbeat = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), _lifetime.Token);
                    if (!await _operation.WaitAsync(0, _lifetime.Token)) continue;
                    try { await Ping(); } finally { _operation.Release(); }
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            { if (!_lifetime.IsCancellationRequested) FailChannel(error); }
        });
    }
    public void SetLinkRateCeiling(long bytesPerSecond)
    {
        if (bytesPerSecond < 0 || bytesPerSecond > MaximumRateBytesPerSecond)
            throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        Interlocked.Exchange(ref _linkRateCeiling, bytesPerSecond);
    }
    // File payload budget, in bytes/s, is one quarter of the video target in bits/s.
    // This is not a link-capacity estimate and excludes JSON/base64/TLS/IP overhead.
    public static long LinkRateForVideoBitrate(int videoBitrateBitsPerSecond) =>
        videoBitrateBitsPerSecond <= 0 ? 0 : Math.Clamp(videoBitrateBitsPerSecond / 32L, MinimumLinkRateBytesPerSecond, MaximumRateBytesPerSecond);

    // Windowed transfers can have responses in flight. A one-way heartbeat
    // must not consume any of those responses while the operation is paused.
    private Task KeepAlive(string id, CancellationToken ct) => Send(new("ping", id), ct);

    // Carry scheduler oversleep forward within one operation. On Windows a
    // requested 3 ms delay can otherwise cost 15.6 ms on every single chunk.
    private async Task<double> Pace(int bytes, Stopwatch clock, CancellationToken ct, string id, double creditSeconds)
    {
        long currentRate = EffectiveRateLimitBytesPerSecond;
        if (currentRate == 0) return 0;
        double remaining = bytes - (clock.Elapsed.TotalSeconds + creditSeconds) * currentRate;
        var heartbeatClock = Stopwatch.StartNew();
        while (remaining > 0 && currentRate != 0)
        {
            ct.ThrowIfCancellationRequested();
            clock.Restart();
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(remaining * 1000 / currentRate, 1, 100)), ct);
            remaining -= clock.Elapsed.TotalSeconds * currentRate;
            if (remaining <= 0) break;
            currentRate = EffectiveRateLimitBytesPerSecond;
            // Downloads wait before acknowledging a chunk. Keep the server's bounded
            // operation alive even at very low budgets; it accepts ping while waiting.
            if (heartbeatClock.Elapsed.TotalSeconds >= 5)
            { await KeepAlive(id, ct); heartbeatClock.Restart(); }
        }
        return currentRate == 0 ? 0 : Math.Clamp(-remaining / currentRate, 0, 0.016);
    }

    private async Task Send(TransferMessage message, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
        Task Write() => FileDataProtocol.Write(_data, message with { Sequence = ++_sent }, deadline.Token);
        try
        {
            if (Bandwidth == null) await Write();
            else await Bandwidth.Send(message.Kind == "chunk" ? SendPriority.File : SendPriority.Control,
                message.Data?.Length ?? 0, Write, deadline.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { throw new ChannelInterrupted(error); }
    }

    private async Task<TransferMessage> Read(CancellationToken ct = default, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct); deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        TransferMessage message;
        try { message = await FileDataProtocol.Read(_data, deadline.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { throw new ChannelInterrupted(error); }
        if (message.Sequence != ++_received) throw new InvalidDataException("Replayed/out-of-order file response");
        return message;
    }

    private async Task<TransferMessage> Response(string id, string kind, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var message = await Read(ct, timeout);
        if (message.Id != id) throw new InvalidDataException("File response request mismatch");
        if (message.Kind == "result" && message.Error is { } error) throw new TransferRejectedException(error);
        if (message.Kind != kind) throw new InvalidDataException("Unexpected file response");
        return message;
    }

    private async Task Ping(CancellationToken ct = default)
    {
        string id = Guid.NewGuid().ToString("N"); await Send(new("ping", id), ct); await Response(id, "pong", ct);
    }

    private async Task Abort(string id)
    {
        try
        {
            await Send(new("cancel", id));
            // Chunks or cumulative acknowledgements may still be in flight.
            // Drain it before the cancel result so the channel stays reusable.
            for (int i = 0; i < FileTransferWindow.MaxChunks + 2; i++)
            {
                var response = await Read();
                if (response.Id != id) throw new InvalidDataException("Cancel response request mismatch");
                if (response.Kind == "result")
                {
                    if (response.Error == "cancelled") return;
                    continue;
                }
                if (response.Kind is not ("chunk" or "complete" or "progress")) throw new InvalidDataException("Invalid cancel response");
            }
            throw new InvalidDataException("Cancel response missing");
        }
        catch (Exception error) { FailChannel(error); }
    }

    private async Task WaitPause(TransferControl? control, CancellationToken ct, string id)
    {
        var interval = Stopwatch.StartNew();
        while (control?.Paused == true)
        {
            ct.ThrowIfCancellationRequested(); _lifetime.Token.ThrowIfCancellationRequested();
            if (interval.Elapsed.TotalSeconds >= 5) { await KeepAlive(id, ct); interval.Restart(); }
            await Task.Delay(100, ct);
        }
    }

    private static void Report(Action<TransferProgress>? progress, long completed, long total, Stopwatch clock, long baseline = 0)
    {
        double speed = (completed - baseline) / Math.Max(.001, clock.Elapsed.TotalSeconds);
        progress?.Invoke(new(completed, total, speed, speed > 0 ? (total - completed) / speed : null));
    }
    public async Task<TransferEntry[]> List(string relative, int offset, CancellationToken ct)
    {
        _ = TransferPaths.Relative(relative, true);
        await _operation.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            string id = Guid.NewGuid().ToString("N");
            await Send(new("list", id, Path: relative, Offset: offset));
            return (await Response(id, "entries")).Entries!;
        }
        catch (Exception error) when (error is ChannelInterrupted or InvalidDataException) { FailChannel(error); throw; }
        finally { _operation.Release(); }
    }
    public async Task<string?> LatestClipboardOffer(CancellationToken ct, bool waitForChannel = false)
    {
        if(!SupportsClipboardFiles)throw new InvalidOperationException("File clipboard not negotiated");
        if (waitForChannel) await _operation.WaitAsync(ct);
        else if (!await _operation.WaitAsync(0, ct)) return null;
        try
        {
            string id=Guid.NewGuid().ToString("N");
            await Send(new("list",id,Path:ClipboardFiles.LatestOfferPath));
            var entries=(await Response(id,"entries")).Entries!;
            if(entries.Length==0)return null;
            if(entries is not [{Directory:true,Length:0} entry]||!ClipboardFiles.IsOfferId(entry.Path))
                throw new InvalidDataException("Invalid clipboard offer reference");
            return entry.Path;
        }
        catch(Exception error)when(error is ChannelInterrupted or InvalidDataException){FailChannel(error);throw;}
        finally{_operation.Release();}
    }

    public async Task<ClipboardFiles> ReadClipboardOffer(string offerId,CancellationToken ct)
    {
        return new ClipboardFiles((await ListClipboardOffer(offerId, ct)).Select(entry => entry.Path).ToArray());
    }

    public async Task<TransferEntry[]> ListClipboardOffer(string offerId, CancellationToken ct)
    {
        if (!SupportsClipboardFiles || !ClipboardFiles.IsOfferId(offerId))
            throw new InvalidDataException("Invalid clipboard offer ID");
        var items = new List<TransferEntry>();
        for(int offset=0;offset<ClipboardFiles.MaximumEntries;offset+=TransferLimits.ListPage)
        {
            var entries=await List(offerId,offset,ct);
            items.AddRange(entries);
            if(entries.Length<TransferLimits.ListPage)break;
        }
        var files=new ClipboardFiles(items.Select(item => item.Path).ToArray());
        if(!ClipboardFiles.Valid(files)||files.Paths.Any(path=>!path.StartsWith(offerId+"/",StringComparison.Ordinal)||path.AsSpan(offerId.Length+1).Contains('/')))
            throw new InvalidDataException("Invalid clipboard offer entries");
        return items.ToArray();
    }

    public async Task CreateDirectory(string relative, CancellationToken ct)
    {
        _ = TransferPaths.Relative(relative);
        await _operation.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            string id = Guid.NewGuid().ToString("N");
            await Send(new("mkdir", id, Path: relative));
            await Response(id, "result");
        }
        catch (Exception error) when (error is ChannelInterrupted or InvalidDataException) { FailChannel(error); throw; }
        finally { _operation.Release(); }
    }
    public async Task<long> ClipboardVersion(CancellationToken ct)
    {
        if(!SupportsClipboardFiles)throw new InvalidOperationException("File clipboard not negotiated");await _operation.WaitAsync(ct);
        try{ct.ThrowIfCancellationRequested();string id=Guid.NewGuid().ToString("N");await Send(new("clipboard-get",id));return (await Response(id,"clipboard-version")).Offset;}
        catch(Exception error)when(error is ChannelInterrupted or InvalidDataException){FailChannel(error);throw;}finally{_operation.Release();}
    }
    public async Task PrepareClipboard(ClipboardFiles files,long expectedVersion,CancellationToken ct)
    {
        if(!SupportsClipboardFiles||!ClipboardFiles.Valid(files)||expectedVersion is <0 or >uint.MaxValue)throw new InvalidDataException("Invalid file clipboard request");await _operation.WaitAsync(ct);
        try{ct.ThrowIfCancellationRequested();string id=Guid.NewGuid().ToString("N");await Send(new("clipboard-set",id,Offset:expectedVersion,Clipboard:files.Own()));await Response(id,"result");}
        catch(Exception error)when(error is ChannelInterrupted or InvalidDataException){FailChannel(error);throw;}finally{_operation.Release();}
    }

    private async Task CommitAcknowledged(string id)
    {
        try { await Send(new("committed", id)); } catch (Exception error) { FailChannel(error); } // The atomic commit is already known successful.
    }
    public async Task<bool> Forget(TransferResumeState resume, CancellationToken ct)
    {
        string? token = resume.Token; if (token is null || !SupportsResume) { await resume.DisposeAsync(); return true; }
        bool entered = false;
        try
        {
            await _operation.WaitAsync(ct); entered = true; string id = Guid.NewGuid().ToString("N");
            await Send(new("forget", id, ResumeToken: token), ct); await Response(id, "result", ct); return true;
        }
        catch (TransferRejectedException error) when (error.Code == "resume-unavailable") { return true; }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        { if (entered) FailChannel(error); return false; }
        finally { if (entered) _operation.Release(); await resume.DisposeAsync(); }
    }
    public Task<TransferMessage> QueryUpload(Guid id, string credential, CancellationToken ct) =>
        InspectUpload("upload-status", id, credential, ct);

    // True means the Host had already committed before this cancellation arrived.
    public async Task<bool> CancelUpload(Guid id, string credential, CancellationToken ct) =>
        (await InspectUpload("upload-cancel", id, credential, ct)).Kind == "committed";

    async Task<TransferMessage> InspectUpload(string kind, Guid transfer, string credential, CancellationToken ct)
    {
        if (!SupportsDurableUpload) throw new TransferRejectedException("resume-unavailable");
        string id = transfer.ToString("N");
        await _operation.WaitAsync(ct);
        try
        {
            await Send(new(kind, id, ResumeToken: credential));
            var reply = await Read();
            if (reply.Id != id) throw new InvalidDataException("Upload status mismatch");
            if (reply.Error is { } error) throw new TransferRejectedException(error);
            if (kind == "upload-cancel" ? reply.Kind is not ("result" or "committed") :
                reply.Kind != "ready" || reply.ResumeToken != credential)
                throw new InvalidDataException("Invalid upload status");
            return reply;
        }
        catch (Exception error) when (error is ChannelInterrupted or InvalidDataException) { FailChannel(error); throw; }
        finally { _operation.Release(); }
    }

    async Task SuspendUpload(string id, long length, Action<TransferProgress>? progress)
    {
        await Send(new("suspend", id));
        for (int i = 0; i <= FileTransferWindow.MaxChunks + 1; i++)
        {
            var reply = await Read();
            if (reply.Id != id) throw new InvalidDataException("Upload suspension mismatch");
            if (reply.Kind == "progress") continue;
            if (reply.Kind == "result" && reply.Error == null && reply.Offset <= length)
            {
                progress?.Invoke(new(reply.Offset, length, 0, null));
                return;
            }
            throw new InvalidDataException("Invalid upload suspension");
        }
        throw new InvalidDataException("Missing upload suspension");
    }

    public async Task Upload(string relative, Stream source, bool overwrite, CancellationToken ct, TransferControl? control = null, Action<TransferProgress>? progress = null, TransferResumeState? resume = null, DurableUpload? durable = null)
    {
        using var job = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token); ct = job.Token;
        relative = TransferPaths.Relative(relative);
        if (!source.CanSeek || source.Length is < 0 or > TransferLimits.MaximumFileBytes) throw new InvalidDataException("Unsupported source stream");
        if (durable != null) durable.Yielded = false;
        if (durable != null && (!SupportsDurableUpload || resume != null || overwrite))
            throw new TransferRejectedException("resume-unavailable");
        bool resumable = SupportsResume && resume is not null;
        if (resume is not null) { if (!resumable) await resume.DisposeAsync(); else resume.Bind(relative, false, source.Length); }
        await _operation.WaitAsync(ct); string id = (durable?.Id ?? Guid.NewGuid()).ToString("N"); bool active = false, success = false;
        try
        {
            long length = source.Length; var clock = Stopwatch.StartNew(); var notification = Stopwatch.StartNew();
            async Task<TransferMessage> Begin()
            {
                if (durable != null)
                    await Send(new("upload-open", id, Path: relative, Length: length, Hash: durable.Hash, ResumeToken: durable.Credential));
                else
                    await Send(new("upload", id, Path: relative, Length: length, Overwrite: overwrite,
                        Resumable: resumable, ResumeToken: resumable ? resume!.Token : null));
                return await Response(id, "ready");
            }
            TransferMessage ready;
            try { ready = await Begin(); }
            catch (TransferRejectedException error) when (error.Code == "resume-unavailable" && resumable && resume!.Token is not null)
            { await resume.DisposeAsync(); resume.Bind(relative, false, length); ready = await Begin(); }
            active = true;
            var window = new FileTransferWindow();
            if (ready.Length != length || ready.Offset > length || (durable is null
                ? resumable != (ready.ResumeToken is not null) || !resumable && ready.Offset != 0
                : ready.ResumeToken != durable.Credential || ready.Hash != durable.Hash || ready.Completed && ready.Offset != length)) throw new InvalidDataException("Upload resume response mismatch");
            long offset = ready.Offset, start = offset;
            long confirmed = offset;
            Bandwidth?.Resume(offset);
            if (resumable) { resume!.Token = ready.ResumeToken; resume.LastStartOffset = offset; }
            bool cached = false;
            using var hash = resumable ? resume!.UploadHash(source, offset, out cached) : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (durable != null) source.Position = offset;
            else if (!cached) await TransferResumeState.HashPrefix(source, offset, hash, ct);
            if (resumable) resume!.LastPrefixReadBytes = cached ? 0 : offset;
            if (resumable && !TransferResumeState.SameHash(ready.Hash!, Convert.ToHexString(hash.GetCurrentHash()))) throw new TransferRejectedException("source-changed");
            if (offset > 0 || durable != null) Report(progress, offset, length, clock, start);
            if (ready.Completed)
            {
                active = false;
                success = true;
                if (resumable) { await CommitAcknowledged(id); await resume!.DisposeAsync(); }
                Report(progress, length, length, clock, start);
                return;
            }
            byte[] buffer = new byte[TransferLimits.ChunkBytes];
            double credit = 0;
            while (offset < length)
            {
                await WaitPause(control, ct, id); ct.ThrowIfCancellationRequested(); var chunkClock = Stopwatch.StartNew();
                long budget = EffectiveRateLimitBytesPerSecond;
                int chunkSize = budget == 0 ? buffer.Length : (int)Math.Clamp(budget / 4, 1, buffer.Length);
                if (Bandwidth != null) chunkSize = Math.Min(chunkSize, Bandwidth.ChunkBytes);
                int size = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(chunkSize, length - offset)), ct);
                if (size == 0) throw new IOException("Source file changed during transfer");
                if (resumable) resume!.BeforeChunk(source, hash, offset);
                if (durable == null) hash.AppendData(buffer, 0, size);
                if (resumable) resume!.AfterChunk(hash, offset + size);
                await Send(new("chunk", id, Offset: offset, Data: size == buffer.Length ? buffer : buffer[..size])); Interlocked.Add(ref _uploadedBytes, size);
                offset += size;
                window.Sent(offset, offset == length);
                while (window.Full || offset == length && window.Pending)
                {
                    var acknowledgement = await Response(id, "progress");
                    window.Confirm(acknowledgement);
                    Bandwidth?.Delivered(acknowledgement.Offset - confirmed, 0);
                    confirmed = acknowledgement.Offset;
                    if (notification.ElapsedMilliseconds >= 100 || acknowledgement.Offset == length)
                    {
                        Report(progress, acknowledgement.Offset, length, clock, start);
                        notification.Restart();
                    }
                }
                if (durable != null && offset < length && (durable.Urgent ||
                    (offset - start >= 8 * 1024 * 1024 || clock.Elapsed.TotalSeconds >= 8) && durable.ShouldYield))
                {
                    active = false;
                    await SuspendUpload(id, source.Length, progress);
                    durable.Yielded = true;
                    return;
                }
                if (Bandwidth == null) credit = await Pace(size, chunkClock, ct, id, credit);
            }
            ct.ThrowIfCancellationRequested();
            await Send(new("complete", id, Hash: durable?.Hash ?? Convert.ToHexString(hash.GetHashAndReset())));
            // A resumed file may require a complete disk read before it can be atomically committed.
            await Response(id, "result", timeout: durable == null ? null : TimeSpan.FromMinutes(10));
            active = false;
            success = true;
            if (resumable) { await CommitAcknowledged(id); await resume!.DisposeAsync(); }
            Report(progress, length, length, clock, start);
        }
        catch (Exception error)
        {
            bool transport = error is ChannelInterrupted || _sessionToken.IsCancellationRequested || _lifetime.IsCancellationRequested;
            bool keep = resumable && resume!.Token is not null && transport;
            if (transport) FailChannel(error);
            else if (active && durable != null && error is not TransferRejectedException)
            {
                try { await SuspendUpload(id, source.Length, progress); }
                catch (Exception failure) { FailChannel(failure); }
            }
            else if (active && durable == null) { await Abort(id); keep = false; }
            if (!keep && resume is not null) await resume.DisposeAsync();
            throw;
        }
        finally { _operation.Release(); if (success && resume is not null) resume.Token = null; }
    }
    public async Task Download(string relative, Func<long, IIncomingTransferFile> destination, CancellationToken ct, TransferControl? control = null, Action<TransferProgress>? progress = null, TransferResumeState? resume = null, ClipboardCheckpoint? checkpoint = null)
    {
        if (checkpoint != null && (!SupportsClipboardDownload || resume != null))
            throw new TransferRejectedException("resume-unavailable");
        using var job = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token); ct = job.Token;
        relative = TransferPaths.Relative(relative); bool resumable = SupportsResume && resume is not null;
        if (resume is not null) { if (!resumable) await resume.DisposeAsync(); else resume.Bind(relative, true, 0); }
        await _operation.WaitAsync(ct); string id = Guid.NewGuid().ToString("N"); bool active = false, success = false;
        IIncomingTransferFile? sink = null;
        try
        {
            async Task<TransferMessage> Begin()
            {
                if (checkpoint is not null)
                {
                    await Send(new("download-open", id, Path: relative, ResumeToken: checkpoint.Token,
                        Offset: checkpoint.Offset, Hash: checkpoint.Prefix));
                    return await Response(id, "ready", timeout: TimeSpan.FromMinutes(10));
                }
                await Send(new("download", id, Path: relative, Resumable: resumable, ResumeToken: resumable ? resume!.Token : null,
                    Offset: resumable && resume!.Token is not null ? resume.Sink!.ReceivedBytes : 0, Hash: resumable && resume!.Token is not null ? resume.Sink!.PrefixHash : null));
                return await Response(id, "ready");
            }
            TransferMessage ready;
            try { ready = await Begin(); }
            catch (TransferRejectedException error) when (error.Code == "resume-unavailable" && resumable && resume!.Token is not null)
            { await resume.DisposeAsync(); resume.Bind(relative, true, 0); ready = await Begin(); }
            active = true;
            int chunks = 0;
            double credit = 0;
            if (resumable != (ready.ResumeToken is not null) || !resumable && ready.Offset != (checkpoint?.Offset ?? 0) || ready.Completed) throw new InvalidDataException("Download resume response mismatch");
            if (resumable)
            {
                if (resume!.Sink is not null && resume.Length != ready.Length) throw new TransferRejectedException("source-changed");
                resume!.Token = ready.ResumeToken; resume.Length = ready.Length;
                sink = resume.Sink ?? destination(ready.Length);
                if (sink is not IResumableIncomingTransferFile retained) throw new InvalidDataException("Destination does not support resume");
                resume.Sink = retained;
                if (retained.ReceivedBytes != ready.Offset || !TransferResumeState.SameHash(ready.Hash!, retained.PrefixHash)) throw new TransferRejectedException("source-changed");
                resume.LastStartOffset = ready.Offset;
            }
            else sink = destination(ready.Length);
            long offset = ready.Offset, start = offset;
            var clock = Stopwatch.StartNew(); var notification = Stopwatch.StartNew();
            if (offset > 0) Report(progress, offset, ready.Length, clock, start);
            while (true)
            {
                var message = await Read();
                if (message.Id != id) throw new InvalidDataException("Download request mismatch");
                switch (message.Kind)
                {
                    case "result" when message.Error is { } rejection:
                        active = false;
                        throw new TransferRejectedException(rejection);
                    case "complete":
                    {
                        if (offset != ready.Length || message.Length != offset) throw new InvalidDataException("Download size mismatch");
                        if (!resumable) active = false;
                        ct.ThrowIfCancellationRequested(); await sink.Commit(message.Hash!, ct); success = true; active = false;
                        if (resumable) { resume!.Sink = null; await sink.DisposeAsync(); sink = null; await resume.DisposeAsync(); await CommitAcknowledged(id); }
                        Report(progress, offset, ready.Length, clock, start); return;
                    }
                }

                if (message.Kind != "chunk") throw new InvalidDataException("Unexpected download operation");
                TransferLimits.ValidateChunk(ready.Length, offset, message.Offset, message.Data!.Length); var chunkClock = Stopwatch.StartNew();
                Interlocked.Add(ref _downloadedBytes, message.Data.Length); await sink.Write(offset, message.Data, ct); offset += message.Data.Length;
                if (notification.ElapsedMilliseconds >= 100 || offset == ready.Length) { Report(progress, offset, ready.Length, clock, start); notification.Restart(); }
                await WaitPause(control, ct, id); ct.ThrowIfCancellationRequested();
                credit = await Pace(message.Data.Length, chunkClock, ct, id, credit);
                if (FileTransferWindow.NeedsAck(++chunks, offset == ready.Length))
                    await Send(new("progress", id, Offset: offset));
            }
        }
        catch (Exception error)
        {
            bool transport = error is ChannelInterrupted || _sessionToken.IsCancellationRequested || _lifetime.IsCancellationRequested;
            bool keep = resumable && resume!.Token is not null && resume.Sink is not null && transport;
            if (transport) FailChannel(error);
            else if (active) { await Abort(id); keep = false; }
            switch (keep)
            {
                case false when resume is not null:
                {
                    bool owned = ReferenceEquals(resume.Sink, sink); await resume.DisposeAsync(); if (owned) sink = null;
                    break;
                }
                case true:
                    sink = null;
                    break;
            }

            throw;
        }
        finally
        {
            try { if (sink is not null) await sink.DisposeAsync(); }
            finally { _operation.Release(); }
            if (success && resume is not null) resume.Token = null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel(); try { await _heartbeat; } catch (OperationCanceledException) { }
        _lifetime.Dispose();
    }
}
