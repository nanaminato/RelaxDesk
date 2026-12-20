using System.Security.Cryptography;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Clipboard;

namespace RelaxDesk.Windows.Transfers;

public enum UploadConflictResolution
{
    Reject,
    Overwrite,
    Rename
}

// One independently authorized operation at a time. Resumable resources remain
// inside the process-local, bounded store; a new grant is mandatory to reattach.
public sealed class FileTransferServer(WindowsFileRoot? root, AccessGate gate, FileTransferResumeStore? resumes = null, Func<bool>? canRetain = null,Func<CancellationToken,Task<IFileClipboardPublisher?>>? clipboardPublisher=null, ClipboardFileSources? fileSources=null, Action<ClipboardPasteProgress>? pasteStarted=null, string? resumeOwner = null, Func<string, CancellationToken, Task<UploadConflictResolution>>? resolveUploadConflict = null, Action<string>? uploadCompleted = null, Action<ClipboardPasteProgress>? uploadStarted = null, bool durableUploads = false, BandwidthCoordinator? bandwidth = null, bool clipboardDownloads = false, Action<long, long>? downloadResumed = null, bool transferBrowse = false)
{
    private sealed class TransportFailure(Exception cause) : IOException("File transport interrupted", cause);
    public static bool IsTransportInterrupted(Exception error) => error is TransportFailure;
    public async Task Run(Stream data, CancellationToken ct)
    {
        if (root is null && fileSources is null) throw new InvalidOperationException("Missing clipboard sources");
        var browser = transferBrowse && resumes?.AllowsBrowsing(root) == true ? new TransferDirectoryBrowser(root!) : null;
        bool CanBrowse() => browser != null && resumes!.AllowsBrowsing(root);
        IncomingTransferFile? upload = null; FileTransferResumeStore.Entry? retained = null; string? activeId = null; string? activeUploadPath = null; bool activeUploadDirect = false;
        ClipboardPasteProgress? activeUploadProgress = null; System.Diagnostics.Stopwatch? activeUploadClock = null;
        FileTransferResumeStore.DurableLease? durable = null;
        long uploadStart = 0;
        var clipboardStages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool interrupted = false;
        string? windowId = null, failedWindow = null;
        int uploadChunks = 0, trailing = 0;
        long incomingSequence = 0, outgoingSequence = 0;
        async Task Send(TransferMessage message)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
            Task Write() => FileDataProtocol.Write(data, message with { Sequence = ++outgoingSequence }, deadline.Token);
            try
            {
                if (bandwidth == null) await Write();
                else await bandwidth.Send(message.Kind == "chunk" ? SendPriority.File : SendPriority.Control,
                    message.Data?.Length ?? 0, Write, deadline.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { throw new TransportFailure(error); }
        }
        void Authorize()
        {
            ct.ThrowIfCancellationRequested();
            if (gate.Allows(SessionCapabilities.FileTransfer)) return;
            ct.ThrowIfCancellationRequested();
            throw new UnauthorizedAccessException("File transfer grant revoked");
        }
        async Task<TransferMessage> Read()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(30));
            TransferMessage message;
            try { message = await FileDataProtocol.Read(data, deadline.Token); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { throw new TransportFailure(error); }
            Authorize();
            if (message.Sequence != ++incomingSequence) throw new InvalidDataException("File data sequence mismatch");
            return message;
        }
        async Task Discard(ClipboardPasteProgress.Phase? terminalPhase = null)
        {
            if (activeUploadProgress is { } progress)
            {
                activeUploadProgress = null;
                activeUploadClock = null;
                if (terminalPhase is { } phase) progress.Finish(phase);
            }
            if (durable is not null)
            {
                try
                {
                    if (upload is not null)
                    {
                        if (terminalPhase == ClipboardPasteProgress.Phase.Cancelled) durable.SetState("cancelled");
                        else upload.Retain();
                        await upload.DisposeAsync();
                        upload = null;
                    }
                }
                finally { durable.Dispose(); durable = null; }
            }
            if (retained is { } entry) { retained = null; upload = null; await resumes!.Remove(entry); }
            else if (upload is { } partial) { upload = null; await partial.DisposeAsync(); }
            activeId = null;
            activeUploadPath = null;
            activeUploadDirect = false;
        }
        async Task<TransferMessage> Acknowledgement(string id)
        {
            while (true)
            {
                var acknowledgement = await Read();
                if (acknowledgement.Kind == "ping" && acknowledgement.Id == windowId) continue;
                if (acknowledgement.Kind == "ping") { await Send(new("pong", acknowledgement.Id)); continue; }
                if (acknowledgement.Id != id) throw new InvalidDataException("File acknowledgement request mismatch");
                return acknowledgement;
            }
        }
        bool IsClipboardSource(string path) => fileSources is not null && ClipboardFileSources.IsOfferPath(path);
        void AuthorizeClipboardSource()
        {
            if (!gate.Allows(SessionCapabilities.ClipboardFiles))
                throw new UnauthorizedAccessException("File clipboard grant absent");
        }
        bool IsDirectUpload(string path) =>
            !path.Contains('/') && !path.StartsWith("RelaxDesk-Clipboard-", StringComparison.OrdinalIgnoreCase);
        static string CandidateRenamedPath(string fileName, int attempt)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);
            string suffix = attempt <= 999 ? $" ({attempt})" : $"-{Guid.NewGuid().ToString("N")[..6]}";
            int maxStem = Math.Max(1, 200 - extension.Length - suffix.Length);
            if (stem.Length > maxStem) stem = stem[..maxStem].TrimEnd('.', ' ');
            if (stem.Length == 0) stem = "file";
            return TransferPaths.Relative(stem + suffix + extension);
        }
        async Task<(IncomingTransferFile File, string Path)> BeginDirectUpload(string requestedPath, long length, bool overwrite)
        {
            if (root is null) throw new UnauthorizedAccessException("Transfer root unavailable");
            try { return (root.CreateUpload(requestedPath, length, overwrite), requestedPath); }
            catch (TransferRejectedException error) when (error.Code == "exists" && !overwrite && resolveUploadConflict is not null)
            {
                var decision = await resolveUploadConflict(requestedPath, ct);
                Authorize();
                switch (decision)
                {
                    case UploadConflictResolution.Overwrite:
                        return (root.CreateUpload(requestedPath, length, overwrite: true), requestedPath);
                    case UploadConflictResolution.Rename:
                        for (int attempt = 1; attempt <= 1005; attempt++)
                        {
                            string candidate = CandidateRenamedPath(requestedPath, attempt);
                            try { return (root.CreateUpload(candidate, length, overwrite: false), candidate); }
                            catch (TransferRejectedException next) when (next.Code == "exists") { }
                        }
                        throw new TransferRejectedException("exists");
                    default:
                        throw new TransferRejectedException("cancelled");
                }
            }
        }
        void AuthorizeClipboardStage(string path, bool createStage = false)
        {
            if (root is null) throw new UnauthorizedAccessException("Clipboard pull is read-only");
            if (fileSources is null) return;
            AuthorizeClipboardSource();
            int separator = path.IndexOf('/');
            string stage = separator < 0 ? path : path[..separator];
            if (clipboardStages.Contains(stage)) return;
            const string prefix = "RelaxDesk-Clipboard-";
            if (!createStage || separator >= 0 || clipboardStages.Count >= TransferPaths.MaximumEntries ||
                !stage.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(stage[prefix.Length..], "N", out _))
                throw new UnauthorizedAccessException("Path is outside this session's clipboard staging area");
            root.CreateDirectory(stage, requireNew: true);
            clipboardStages.Add(stage);
        }
        async Task Download(TransferMessage request)
        {
            bool pinned = request.Kind == "download-open";
            bool fromClipboard = pinned || IsClipboardSource(request.Path!);
            TransferReadFile? legacySource = null;
            ClipboardPasteProgress? paste = null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (fileSources is not null && !fromClipboard)
                    throw new UnauthorizedAccessException("Downloads require a copied file selection");
                if (fromClipboard)
                {
                    AuthorizeClipboardSource();
                    if (request.Resumable) throw new TransferRejectedException("resume-unavailable");
                    legacySource = pinned
                        ? await resumes!.DownloadTree(resumeOwner!, request.ResumeToken!, allowBrowse: CanBrowse()).Open(request.Path!)
                        : fileSources!.OpenRead(request.Path!);
                }
                else if (request.Resumable)
                {
                    retained = request.ResumeToken is null ? await resumes!.Begin(request.Path!, 0, false, true, resumeOwner) : await resumes!.Resume(request.ResumeToken, request.Path!, 0, false, true, resumeOwner);
                    activeId = request.Id;
                }
                else legacySource = root!.OpenRead(request.Path!);
                var source = retained?.Source ?? legacySource!; long length = source.Stream.Length;
                if (fromClipboard && pasteStarted is not null)
                {
                    paste = new ClipboardPasteProgress(Path.GetFileName(request.Path!), length);
                    pasteStarted(paste);
                }
                long offset = request.ResumeToken is null ? 0 : request.Offset;
                if (offset > length || retained is not null && offset > retained.SentBytes) throw new TransferRejectedException("resume-unavailable");
                bool cached = retained is not null && (retained.CurrentHash is not null && retained.CurrentOffset == offset || retained.PreviousHash is not null && retained.PreviousOffset == offset);
                using var hash = cached ? (retained!.CurrentOffset == offset && retained.CurrentHash is not null ? retained.CurrentHash.Clone() : retained.PreviousHash!.Clone()) : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[TransferLimits.ChunkBytes]; source.Stream.Position = cached ? offset : 0;
                for (long done = cached ? offset : 0; done < offset;)
                {
                    Authorize();
                    if (pinned) AuthorizeClipboardSource();
                    int size = await source.Stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offset - done)), ct);
                    if (size == 0) throw new TransferRejectedException("source-changed"); hash.AppendData(buffer, 0, size); done += size;
                }
                string prefix = Convert.ToHexString(hash.GetCurrentHash());
                if (request.ResumeToken is not null && !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(prefix), Convert.FromHexString(request.Hash!))) throw new TransferRejectedException("source-changed");
                if (pinned && offset > 0) downloadResumed?.Invoke(offset, length);
                var window = new FileTransferWindow();
                await Send(new("ready", request.Id, Length: length, Offset: offset, ResumeToken: retained?.Token, Hash: retained is null ? null : prefix));
                while (offset < length)
                {
                    Authorize();
                    if (fromClipboard) AuthorizeClipboardSource();
                    int size = await source.Stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - offset)), ct); if (size == 0) throw new IOException("Source size changed");
                    if (retained is not null) { retained.PreviousHash?.Dispose(); retained.PreviousHash = hash.Clone(); retained.PreviousOffset = offset; }
                    hash.AppendData(buffer, 0, size);
                    if (retained is not null) { retained.CurrentHash?.Dispose(); retained.CurrentHash = hash.Clone(); retained.CurrentOffset = offset + size; }
                    if (retained is not null) retained.SentBytes = Math.Max(retained.SentBytes, offset + size);
                    await Send(new("chunk", request.Id, Offset: offset, Data: size == buffer.Length ? buffer : buffer[..size]));
                    bandwidth?.Delivered(size, 0);
                    offset += size;
                    window.Sent(offset, offset == length);
                    while (window.Full || offset == length && window.Pending)
                    {
                        var acknowledgement = await Acknowledgement(request.Id);
                        if (acknowledgement.Kind == "cancel")
                        {
                            paste?.Finish(ClipboardPasteProgress.Phase.Cancelled);
                            await Discard();
                            await Send(new("result", request.Id, Error: "cancelled"));
                            return;
                        }
                        window.Confirm(acknowledgement);
                        paste?.Report(acknowledgement.Offset, acknowledgement.Offset / Math.Max(.001, clock.Elapsed.TotalSeconds));
                        paste?.CheckCancellation();
                    }
                }
                paste?.CheckCancellation();
                await Send(new("complete", request.Id, Length: offset, Hash: Convert.ToHexString(hash.GetHashAndReset())));
                paste?.Finish(ClipboardPasteProgress.Phase.Ready);
                if (retained is not null)
                {
                    var final = await Acknowledgement(request.Id);
                    if (final.Kind is not ("committed" or "cancel")) throw new InvalidDataException("Download commit acknowledgement missing");
                    await Discard(); if (final.Kind == "cancel") await Send(new("result", request.Id, Error: "cancelled"));
                }
            }
            catch (Exception error)
            {
                paste?.Finish(error is OperationCanceledException or TransferRejectedException { Code: "cancelled" }
                    ? ClipboardPasteProgress.Phase.Cancelled : ClipboardPasteProgress.Phase.Failed);
                throw;
            }
            finally { if (legacySource is not null) await legacySource.DisposeAsync(); }
        }
        try
        {
            while (true)
            {
                var message = await Read();
                try
                {
                    // A disk/permission failure can race already submitted chunks
                    // or ACKs. Consume only the bounded tail of that failed operation.
                    if (message.Id == failedWindow && message.Kind is "chunk" or "progress" or "ping" or "cancel")
                    {
                        if (++trailing > FileTransferWindow.MaxChunks + 2) throw new InvalidDataException("Excess file tail");
                        if (message.Kind == "cancel")
                        {
                            failedWindow = null;
                            await Send(new("result", message.Id, Error: "cancelled"));
                        }
                        continue;
                    }
                    if (message.Kind is "upload" or "upload-open" or "download" or "download-open" && upload is null && retained is null)
                    {
                        windowId = message.Id;
                        uploadChunks = 0;
                        failedWindow = null;
                    }
                    if (message.Kind is "upload-open" or "upload-cancel" or "upload-status" or "suspend" &&
                        (!durableUploads || resumes is null || string.IsNullOrEmpty(resumeOwner)))
                        throw new InvalidDataException("Durable uploads not negotiated");
                    if (message.Kind is "browse-list" or "browse-pin" or "download-pin" or "download-page" or "download-release" or "download-open")
                    {
                        if (!clipboardDownloads || fileSources == null || resumes == null || string.IsNullOrEmpty(resumeOwner) ||
                            upload != null || retained != null || durable != null)
                            throw new TransferRejectedException("access-denied");
                        AuthorizeClipboardSource();
                        if (message.Kind is "browse-list" or "browse-pin" && !CanBrowse())
                            throw new TransferRejectedException("access-denied");
                        if (message.Kind == "browse-list")
                        {
                            var entries = browser!.List(message.Path!, (int)message.Offset, ct);
                            Authorize();
                            AuthorizeClipboardSource();
                            await Send(new("entries", message.Id, Offset: message.Offset, Entries: entries));
                        }
                        else if (message.Kind == "download-release")
                        {
                            resumes.ReleaseDownload(resumeOwner, message.ResumeToken!);
                            await Send(new("result", message.Id));
                        }
                        else if (message.Kind == "download-open") await Download(message);
                        else
                        {
                            var added = message.Kind switch
                            {
                                "browse-pin" => browser!.Pin(message.Path!, ct),
                                "download-pin" => fileSources.Pin(message.Path!, ct),
                                _ => null
                            };
                            Authorize();
                            AuthorizeClipboardSource();
                            var tree = resumes.DownloadTree(resumeOwner, message.ResumeToken!, added, CanBrowse());
                            var page = tree.Entries.Skip((int)message.Offset).Take(TransferLimits.ListPage).ToArray();
                            await Send(new("entries", message.Id, Offset: message.Offset, Entries: page));
                        }
                        continue;
                    }
                    if (fileSources != null && (message.Resumable || message.Kind == "forget"))
                        throw new InvalidDataException("Legacy resume cannot access clipboard files");
                    if (message.Resumable && resumes is null) throw new InvalidDataException("File resume not negotiated");
                    switch (message.Kind)
                    {
                        case "clipboard-get" or "clipboard-set" when upload is null&&retained is null:
                        {
                            if(clipboardPublisher is null||!gate.Allows(SessionCapabilities.ClipboardFiles))throw new UnauthorizedAccessException("File clipboard grant absent");
                            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(3));
                            try
                            {
                                var publisher=await clipboardPublisher(deadline.Token)??throw new UnauthorizedAccessException("Clipboard provider unavailable");
                                if(!gate.Allows(SessionCapabilities.ClipboardFiles))throw new UnauthorizedAccessException("Clipboard grant revoked");
                                if(message.Kind=="clipboard-get")await Send(new("clipboard-version",message.Id,Offset:await publisher.ClipboardVersion(deadline.Token)));
                                else{foreach(string path in message.Clipboard!.Paths)AuthorizeClipboardStage(path);_=root!.ResolveClipboard(message.Clipboard);if(!await publisher.PrepareFiles(message.Clipboard,message.Offset,deadline.Token))throw new TransferRejectedException("clipboard-changed");await Send(new("result",message.Id));}
                            }
                            catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new TransferRejectedException("busy");}
                            break;
                        }
                        case "ping" when message.Id == windowId: break;
                        case "ping": await Send(new("pong", message.Id)); break;
                        case "list" when upload is null && retained is null:
                            if(fileSources is not null && message.Path==ClipboardFiles.LatestOfferPath)
                            {
                                AuthorizeClipboardSource();
                                if(message.Offset!=0)throw new InvalidDataException("Invalid clipboard offer query");
                                await Send(new("entries",message.Id,Entries:fileSources.Latest()));
                                break;
                            }
                            bool offered = IsClipboardSource(message.Path!);
                            if (offered) AuthorizeClipboardSource();
                            else if (fileSources is not null) throw new UnauthorizedAccessException("Listing requires a copied file selection");
                            var entries = offered ? fileSources!.List(message.Path!, checked((int)message.Offset)) : root!.List(message.Path!, checked((int)message.Offset));
                            await Send(new("entries", message.Id, Offset: message.Offset, Entries: entries)); break;
                        case "mkdir" when upload is null && retained is null:
                            bool createStage = fileSources is not null && !message.Path!.Contains('/');
                            AuthorizeClipboardStage(message.Path!, createStage);
                            if (!createStage) root!.CreateDirectory(message.Path!);
                            await Send(new("result", message.Id)); break;
                        case "forget" when upload is null && retained is null && resumes is not null:
                            await resumes.Forget(message.ResumeToken!, resumeOwner); await Send(new("result", message.Id)); break;
                        case "upload-status" or "upload-cancel" when upload is null && retained is null:
                            using (var lease = resumes!.OpenDurable(resumeOwner!, message))
                            {
                                if (message.Kind == "upload-cancel")
                                {
                                    await lease.Cancel();
                                    await Send(new(lease.Committed ? "committed" : "result", message.Id));
                                }
                                else
                                {
                                    var info = lease.Record ?? throw new TransferRejectedException("resume-unavailable");
                                    if (info.State == "cancelled") throw new TransferRejectedException("cancelled");
                                    await Send(new("ready", message.Id, Length: info.Length, Offset: info.Offset,
                                        Hash: info.Hash, ResumeToken: message.ResumeToken, Completed: lease.Committed));
                                }
                            }
                            break;
                        case "suspend" when durable != null && message.Id == activeId:
                            activeUploadProgress?.CheckCancellation();
                            durable.Confirm(upload!, "open");
                            long suspendedAt = upload!.ReceivedBytes;
                            await Discard(ClipboardPasteProgress.Phase.Paused);
                            windowId = null;
                            await Send(new("result", message.Id, Offset: suspendedAt));
                            break;
                        case "upload-open" or "upload" when upload is null && retained is null:
                            bool directUpload = IsDirectUpload(message.Path!);
                            if (!directUpload) AuthorizeClipboardStage(message.Path!);
                            else if (root is null) throw new UnauthorizedAccessException("Clipboard pull is read-only");
                            string targetPath = message.Path!;
                            if (message.Kind == "upload-open")
                            {
                                if (!directUpload) throw new TransferRejectedException("path-denied");
                                durable = resumes!.OpenDurable(resumeOwner!, message);
                                upload = await durable.Open(message, BeginDirectUpload, resolveUploadConflict, ct);
                                Authorize();
                                targetPath = durable.Record?.Destination ?? targetPath;
                                if (durable.Committed)
                                {
                                    await Discard();
                                    await Send(new("ready", message.Id, Length: message.Length, Offset: message.Length,
                                        Hash: message.Hash, ResumeToken: message.ResumeToken, Completed: true));
                                    break;
                                }
                            }
                            else if (message.Resumable)
                            {
                                retained = message.ResumeToken is null ? await resumes!.Begin(message.Path!, message.Length, message.Overwrite, false, resumeOwner) : await resumes!.Resume(message.ResumeToken, message.Path!, message.Length, message.Overwrite, false, resumeOwner);
                                upload = retained.Upload;
                            }
                            else if (directUpload) (upload, targetPath) = await BeginDirectUpload(message.Path!, message.Length, message.Overwrite);
                            else upload = root!.CreateUpload(message.Path!, message.Length, message.Overwrite);
                            activeId = message.Id;
                            uploadStart = upload?.ReceivedBytes ?? 0;
                            activeUploadPath = targetPath;
                            activeUploadDirect = directUpload;
                            if (directUpload && uploadStarted is not null)
                            {
                                activeUploadProgress = new ClipboardPasteProgress(targetPath, message.Length);
                                activeUploadClock = System.Diagnostics.Stopwatch.StartNew();
                                activeUploadProgress.Report(uploadStart, 0);
                                uploadStarted(activeUploadProgress);
                            }
                            await Send(new("ready", message.Id, Length: message.Length, Offset: retained?.Committed == true ? retained.Length : upload!.ReceivedBytes,
                                ResumeToken: durable != null ? message.ResumeToken : retained?.Token, Hash: durable != null ? message.Hash : retained is null ? null : retained.Committed ? retained.FinalHash : upload!.PrefixHash, Completed: retained?.Committed == true)); break;
                        case "chunk" when upload is not null && message.Id == activeId:
                            if (fileSources is not null && !activeUploadDirect) AuthorizeClipboardSource();
                            activeUploadProgress?.CheckCancellation();
                            await upload.Write(message.Offset, message.Data!, ct);
                            if (activeUploadProgress is not null && activeUploadClock is not null)
                                activeUploadProgress.Report(upload.ReceivedBytes, (upload.ReceivedBytes - uploadStart) / Math.Max(.001, activeUploadClock.Elapsed.TotalSeconds));
                            if (FileTransferWindow.NeedsAck(++uploadChunks, upload.ReceivedBytes == upload.ExpectedBytes))
                            {
                                durable?.Confirm(upload);
                                await Send(new("progress", message.Id, Offset: upload.ReceivedBytes, Length: upload.ExpectedBytes));
                            }
                            break;
                        case "complete" when upload is not null && message.Id == activeId:
                            if (fileSources is not null && !activeUploadDirect) AuthorizeClipboardSource();
                            activeUploadProgress?.CheckCancellation();
                            activeUploadProgress?.Finish(ClipboardPasteProgress.Phase.Verifying);
                            if (durable != null)
                            {
                                if (durable.Record!.Hash != message.Hash) throw new TransferRejectedException("source-changed");
                                durable.Confirm(upload, "committing");
                            }
                            Authorize();
                            await upload.Commit(message.Hash!, ct, Authorize);
                            await upload.DisposeAsync();
                            upload = null;
                            if (durable != null)
                            {
                                durable.SetState("committed");
                                durable.Dispose();
                                durable = null;
                            }
                            string? finishedPath = activeUploadDirect ? activeUploadPath : null;
                            var finishedProgress = activeUploadProgress;
                            activeUploadProgress = null; activeUploadClock = null;
                            activeUploadPath = null; activeUploadDirect = false;
                            if (retained is not null) { retained.Upload = null; retained.Committed = true; retained.FinalHash = message.Hash!; } else activeId = null;
                            finishedProgress?.Finish(ClipboardPasteProgress.Phase.Ready);
                            if (finishedPath is not null) uploadCompleted?.Invoke(finishedPath);
                            await Send(new("result", message.Id));
                            break;
                        case "committed" when retained is { Download: false, Committed: true } && message.Id == activeId:
                            await Discard(); break;
                        case "cancel" when message.Id == windowId || message.Id == activeId:
                            await Discard(ClipboardPasteProgress.Phase.Cancelled); await Send(new("result", message.Id, Error: "cancelled")); break;
                        case "download" when upload is null && retained is null: await Download(message); break;
                        default: throw new InvalidDataException("Invalid transfer state/operation");
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // Transport IO escapes to suspension, not an attempted write
                    // of a per-file error on an already broken stream.
                    if (error is TransportFailure) throw;
                    if (message.Id == windowId) { failedWindow = windowId; trailing = 0; windowId = null; }
                    await Discard(error is TransferRejectedException { Code: "cancelled" } ? ClipboardPasteProgress.Phase.Cancelled : ClipboardPasteProgress.Phase.Failed);
                    string reason = error is TransferRejectedException rejected ? rejected.Code : error is InvalidDataException ? "invalid-data" : error is UnauthorizedAccessException ? "access-denied" : "file-io";
                    await Send(new("result", message.Id, Error: reason));
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        { interrupted = error is not TransferRejectedException; throw; }
        finally
        {
            if (durable != null) await Discard(ClipboardPasteProgress.Phase.Paused);
            activeUploadProgress?.Finish(ClipboardPasteProgress.Phase.Failed);
            activeUploadProgress = null;
            activeUploadClock = null;
            if (retained is { } entry) { retained = null; upload = null; await resumes!.Suspend(entry, interrupted && canRetain?.Invoke() == true); }
            else if (upload is not null) await upload.DisposeAsync();
        }
    }
}
