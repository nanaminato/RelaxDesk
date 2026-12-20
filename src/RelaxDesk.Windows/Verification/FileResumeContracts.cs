using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Windows.Verification;

public static class FileResumeContracts
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class Link : IAsyncDisposable
    {
        public readonly TcpClient Client, Server;
        public readonly FileTransferClient Files;
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromMinutes(15));
        private readonly Task _worker;
        public Exception? Error;
        public Link(TcpClient client, TcpClient server, WindowsFileRoot root, FileTransferResumeStore store, string? dropKind = null, string? owner = null, UploadConflictResolution? conflict = null)
        {
            Client = client; Server = server; Client.NoDelay = Server.NoDelay = true;
            var gate = new AccessGate(); gate.Approve([SessionCapabilities.FileTransfer]);
            _worker = Task.Run(async () => { try { await new FileTransferServer(root, gate, store, () => true, resumeOwner: owner, durableUploads: owner != null, resolveUploadConflict: conflict is null ? null : (_, _) => Task.FromResult(conflict.Value)).Run(server.GetStream(), _stop.Token); } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { Error = e; } finally { Server.Dispose(); } });
            Files = new(dropKind is null ? client.GetStream() : new DropEnvelope(client.GetStream(), dropKind), _stop.Token, maximumBytesPerSecond: owner != null ? 0 : 20 * 1024 * 1024, supportsResume: true, supportsDurableUpload: owner != null);
        }
        public static async Task<Link> Open(WindowsFileRoot root, FileTransferResumeStore store, string? dropKind = null, string? owner = null, UploadConflictResolution? conflict = null)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            try { var client = new TcpClient(); await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint); var server = await listener.AcceptTcpClientAsync(); return new(client, server, root, store, dropKind, owner, conflict); }
            finally { listener.Stop(); }
        }
        public void Cut() => Client.Close();
        public Task Ended => _worker;
        public async ValueTask DisposeAsync() { _stop.Cancel(); Client.Dispose(); await _worker; await Files.DisposeAsync(); _stop.Dispose(); }
    }

    private sealed class DropEnvelope(Stream inner, string kind) : Stream
    {
        private readonly byte[] _header = new byte[4];
        private byte[]? _body;
        private int _copied;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int size = await inner.ReadAsync(buffer, ct); if (size == 0) return 0;
            if (_body is null)
            {
                buffer.Span[..size].CopyTo(_header.AsSpan(_copied)); _copied += size;
                if (_copied == 4) { int length = BinaryPrimitives.ReadInt32LittleEndian(_header); if (length is < 2 or > FileDataProtocol.EnvelopeLimit) throw new InvalidDataException("Test envelope invalid"); _body = new byte[length]; _copied = 0; }
            }
            else
            {
                buffer.Span[..size].CopyTo(_body.AsSpan(_copied)); _copied += size;
                if (_copied == _body.Length)
                {
                    bool cut;
                    if (_body[0] == FileDataProtocol.ChunkTag) cut = kind == "chunk";
                    else { using var json = JsonDocument.Parse(_body); cut = json.RootElement.GetProperty("Kind").GetString() == kind && (!json.RootElement.TryGetProperty("Error", out var error) || error.ValueKind == JsonValueKind.Null); } _body = null; _copied = 0;
                    if (cut) { inner.Dispose(); throw new IOException("Injected lost final envelope"); }
                }
            }
            return size;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            int header = 4 + FileDataProtocol.ChunkHeaderBytes;
            if (kind == "chunk-write" && buffer.Length > header && buffer.Span[4] == FileDataProtocol.ChunkTag)
            {
                // v2 sends the binary header and payload in one pooled write. Cut inside that frame.
                await inner.WriteAsync(buffer[..header], ct);
                inner.Dispose();
                throw new IOException("Injected unsent chunk payload");
            }
            await inner.WriteAsync(buffer, ct);
        }
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush(); public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
    public static async Task Durable(string fixtures, bool large)
    {
        string directory = Path.Combine(Path.GetFullPath(fixtures), "upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var root = new WindowsFileRoot(directory);
        var ct = CancellationToken.None;
        const string owner = "authenticated-fixture-A";
        static void Check(bool result) { if (!result) throw new InvalidDataException("Durable upload contract failed"); }
        static async Task Reject(Task action, string reason)
        {
            try { await action; }
            catch (TransferRejectedException e) when (e.Code == reason) { return; }
            throw new InvalidDataException("Expected " + reason);
        }
        static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        long[] sizes = large ? [1L << 30, (4L << 30) + 123] : [0, 17, 4 * 1024 * 1024 + 7];
        foreach (long length in sizes)
        {
            string name = $"{length}.bin";
            var sourcePath = Path.Combine(directory, "generated.source");
            await using var source = new FileStream(sourcePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                65536, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            source.SetLength(length);
            if (length > 0)
            {
                source.Position = length - 1;
                source.WriteByte(123);
                source.Position = 0;
            }
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(source));
            var id = Guid.NewGuid();
            string proof = Secret();
            var ticket = new DurableUpload(id, proof, hash);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            if (length > 65536)
            {
                await using var firstStore = new FileTransferResumeStore(directory);
                await using var interrupted = await Link.Open(root, firstStore, "progress", owner);
                try { await interrupted.Files.Upload(name, source, false, ct, durable: ticket); throw new InvalidDataException(); }
                catch (IOException) { }
                await interrupted.Ended;
                Check(!File.Exists(Path.Combine(directory, name)));
            }
            await using var store = new FileTransferResumeStore(directory);
            await using (var second = await Link.Open(root, store, "result", owner))
            {
                if (length > 65536)
                {
                    var status = await second.Files.QueryUpload(id, proof, ct);
                    Check(status.Offset > 0 && status.Offset < length);
                    Console.WriteLine($"resume length={length} checkpoint={status.Offset}");
                    await Reject(second.Files.QueryUpload(id, Secret(), ct), "resume-unavailable");
                    await using var other = await Link.Open(root, store, owner: "authenticated-fixture-B");
                    await Reject(other.Files.QueryUpload(id, proof, ct), "resume-unavailable");
                    await Reject(second.Files.Upload(name, source, false, ct, durable: new(id, proof, Secret())), "source-changed");
                }
                try { await second.Files.Upload(name, source, false, ct, durable: ticket); throw new InvalidDataException(); }
                catch (IOException) { }
                await second.Ended;
            }
            await using var final = await Link.Open(root, store, owner: owner);
            Check((await final.Files.QueryUpload(id, proof, ct)).Completed);
            await final.Files.Upload(name, source, false, ct, durable: ticket);
            Check(await final.Files.CancelUpload(id, proof, ct));
            var output = Path.Combine(directory, name);
            await using (var file = File.OpenRead(output))
                Check(file.Length == length && Convert.ToHexString(await SHA256.HashDataAsync(file)) == hash);
            await Reject(final.Files.Upload(name, source, false, ct, durable: new(Guid.NewGuid(), Secret(), hash)), "exists");
            File.Delete(output);
            Console.WriteLine($"PASS durable bytes={length} elapsed_ms={timer.ElapsedMilliseconds} sha256={hash}");
        }
        if (!large)
        {
            await using var store = new FileTransferResumeStore(directory);
            await using var link = await Link.Open(root, store, owner: owner);
            var id = Guid.NewGuid();
            string proof = Secret();
            var source = new MemoryStream(RandomNumberGenerator.GetBytes(10 * 1024 * 1024));
            var hash = Convert.ToHexString(SHA256.HashData(source));
            var ticket = new DurableUpload(id, proof, hash, () => true);
            await link.Files.Upload("slice.bin", source, false, ct, durable: ticket);
            Check(ticket.Yielded && (await link.Files.QueryUpload(id, proof, ct)).Offset > 0);
            string conflict = Path.Combine(directory, "slice.bin");
            await File.WriteAllBytesAsync(conflict, [42]);
            await Reject(link.Files.Upload("slice.bin", source, false, ct, durable: ticket), "exists");
            Check(!await link.Files.CancelUpload(id, proof, ct));
            Check(!await link.Files.CancelUpload(id, proof, ct));
            Check(File.ReadAllBytes(conflict) is [42]);
            File.Delete(conflict);
            await Reject(link.Files.Upload("slice.bin", source, false, ct, durable: ticket), "cancelled");
            var mismatch = Guid.NewGuid();
            await Reject(link.Files.Upload("damaged.bin", new MemoryStream([1, 2, 3]), false, ct,
                durable: new(mismatch, proof, Secret())), "invalid-data");
            Check(!File.Exists(Path.Combine(directory, "damaged.bin")));
            Check(!await link.Files.CancelUpload(mismatch, proof, ct));
            await File.WriteAllBytesAsync(conflict, [42]);
            await using (var rename = await Link.Open(root, store, owner: owner, conflict: UploadConflictResolution.Rename))
            {
                var renamed = new DurableUpload(Guid.NewGuid(), Secret(), hash, () => true);
                await rename.Files.Upload("slice.bin", source, false, ct, durable: renamed);
                Check(renamed.Yielded);
                await rename.Files.Upload("slice.bin", source, false, ct, durable: renamed);
                Check(File.ReadAllBytes(conflict) is [42]);
                string other = Path.Combine(directory, "slice (1).bin");
                Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(other))) == hash);
                File.Delete(other);
            }
            await using (var overwrite = await Link.Open(root, store, owner: owner, conflict: UploadConflictResolution.Overwrite))
            {
                var approved = new DurableUpload(Guid.NewGuid(), Secret(), hash, () => true);
                await overwrite.Files.Upload("slice.bin", source, false, ct, durable: approved);
                Check(approved.Yielded);
                await Reject(link.Files.Upload("slice.bin", source, false, ct, durable: approved), "exists");
                Check(File.ReadAllBytes(conflict) is [42]);
                await overwrite.Files.Upload("slice.bin", source, false, ct, durable: approved);
                Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(conflict))) == hash);
            }
            File.Delete(conflict);
            Check(!Directory.EnumerateFiles(directory).Any());
            Console.WriteLine("PASS durable suspension, duplicate cancellation, no cancelled replay");
        }
        Directory.Delete(directory);
    }

    public static async Task Run(string fixtures)
    {
        string fixture = Path.Combine(Path.GetFullPath(fixtures), "resume-" + Guid.NewGuid().ToString("N"));
        string host = Path.Combine(fixture, "host"), local = Path.Combine(fixture, "local"); Directory.CreateDirectory(host); Directory.CreateDirectory(local);
        var root = new WindowsFileRoot(host); var localRoot = new WindowsFileRoot(local); int count = 0;
        void Check(bool value) { if (!value) throw new InvalidDataException($"Resume contract {count + 1}"); count++; }
        async Task Interrupted(Task task) { bool failed = false; try { await task; } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { failed = true; } Check(failed); }
        byte[] bytes = RandomNumberGenerator.GetBytes(4 * 1024 * 1024 + 17); string digest = Convert.ToHexString(SHA256.HashData(bytes));
        using (var queueDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        await using (var queueStore = new FileTransferResumeStore(host))
        {
            var ct = queueDeadline.Token;
            string sourcePath = Path.Combine(local, "queued-resume.bin");
            await File.WriteAllBytesAsync(sourcePath, bytes, ct);
            await using var first = await Link.Open(root, queueStore, "progress");
            await using var initialQueue = new FileTransferQueue(first.Files, ct);
            Guid job = (await initialQueue.EnqueueUploads([sourcePath], "", ct)).Single();
            await first.Ended.WaitAsync(ct);
            await using var saved = await initialQueue.DetachForRecovery();
            Check(saved.Count == 1 && !File.Exists(Path.Combine(host, "queued-resume.bin")));

            await using var replacement = await Link.Open(root, queueStore);
            await using var restoredQueue = new FileTransferQueue(replacement.Files, ct);
            await restoredQueue.Restore(saved, ct);
            while (restoredQueue.Status().Pending != 0) await Task.Delay(20, ct);
            var restored = restoredQueue.Snapshot().Single();
            Check(restored.Id == job && restored.State == TransferJobState.Completed &&
                restored.ResumedFrom > 0 && restored.ResumedFrom < bytes.Length);
            await using var received = File.OpenRead(Path.Combine(host, "queued-resume.bin"));
            Check(Convert.ToHexString(await SHA256.HashDataAsync(received, ct)) == digest);
            Console.WriteLine($"PASS Windows file queue restored the same job at byte {restored.ResumedFrom} with matching SHA-256");
        }
        await using (var store = new FileTransferResumeStore(host))
        {
            string scope = await store.Scope();
            await using var uploadState = new TransferResumeState();
            await using (var first = await Link.Open(root, store))
            {
                bool cut = false; using var source = new MemoryStream(bytes);
                await Interrupted(first.Files.Upload("uploaded.bin", source, false, default, progress: p => { if (!cut && p.Completed >= 512 * 1024) { cut = true; first.Cut(); } }, resume: uploadState));
                await first.Ended; Check(uploadState.Available && !File.Exists(Path.Combine(host, "uploaded.bin")));
            }
            Check(Directory.GetFiles(host, ".relaxdesk-*.partial").Length == 1 && await store.Scope() == scope);
            bool pinned = false; try { Directory.Move(host, host + "-moved"); } catch (IOException) { pinned = true; }
            Check(pinned);
            await using (var second = await Link.Open(root, store))
            {
                using var source = new MemoryStream(bytes); await second.Files.Upload("uploaded.bin", source, false, default, resume: uploadState);
                _ = await second.Files.List("", 0, default); // Ensure commit acknowledgement is processed.
                Check(uploadState.LastStartOffset >= 512 * 1024 && second.Files.UploadedBytes == bytes.LongLength - uploadState.LastStartOffset);
                Check(!uploadState.Available && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(host, "uploaded.bin")))) == digest);
            }
            Check(!Directory.GetFiles(host, ".relaxdesk-*.partial").Any());
            await using var downloadState = new TransferResumeState();
            await using (var first = await Link.Open(root, store))
            {
                bool cut = false;
                await Interrupted(first.Files.Download("uploaded.bin", size => localRoot.CreateUpload("downloaded.bin", size, false), default, progress: p => { if (!cut && p.Completed >= 512 * 1024) { cut = true; first.Cut(); } }, resume: downloadState));
                await first.Ended; Check(downloadState.Available && !File.Exists(Path.Combine(local, "downloaded.bin")));
            }
            Check(Directory.GetFiles(local, ".relaxdesk-*.partial").Length == 1);
            bool locked = false; try { using var writer = File.OpenWrite(Path.Combine(host, "uploaded.bin")); } catch (IOException) { locked = true; }
            Check(locked);
            await using (var second = await Link.Open(root, store))
            {
                await second.Files.Download("uploaded.bin", size => localRoot.CreateUpload("downloaded.bin", size, false), default, resume: downloadState);
                _ = await second.Files.List("", 0, default);
                Check(downloadState.LastStartOffset >= 512 * 1024 && second.Files.DownloadedBytes == bytes.LongLength - downloadState.LastStartOffset);
                Check(!downloadState.Available && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(local, "downloaded.bin")))) == digest);
            }
            Check(!Directory.GetFiles(local, ".relaxdesk-*.partial").Any());

            // A different source prefix cannot append to somebody else's partial.
            await using var changed = new TransferResumeState();
            await using (var first = await Link.Open(root, store))
            {
                bool cut = false; using var source = new MemoryStream(bytes);
                await Interrupted(first.Files.Upload("changed.bin", source, false, default, progress: p => { if (!cut && p.Completed >= 512 * 1024) { cut = true; first.Cut(); } }, resume: changed)); await first.Ended;
            }
            await using (var next = await Link.Open(root, store))
            {
                byte[] altered = bytes.ToArray(); altered[0] ^= 0xFF; using var source = new MemoryStream(altered); bool rejected = false;
                try { await next.Files.Upload("changed.bin", source, false, default, resume: changed); } catch (TransferRejectedException e) when (e.Code == "source-changed") { rejected = true; }
                Check(rejected && !changed.Available && !File.Exists(Path.Combine(host, "changed.bin")));
            }
            Check(!Directory.GetFiles(host, ".relaxdesk-*.partial").Any());

            // Explicit cancellation still removes the partial and frees both scopes.
            await using var cancelled = new TransferResumeState(); using var cancel = new CancellationTokenSource();
            await using (var link = await Link.Open(root, store))
            {
                using var source = new MemoryStream(bytes);
                await Interrupted(link.Files.Upload("cancelled.bin", source, false, cancel.Token, progress: p => { if (p.Completed >= 512 * 1024) cancel.Cancel(); }, resume: cancelled));
                _ = await link.Files.List("", 0, default); Check(!cancelled.Available && !Directory.GetFiles(host, ".relaxdesk-*.partial").Any());
            }
            await using var forgotten = new TransferResumeState();
            await using (var link = await Link.Open(root, store))
            {
                using var source = new MemoryStream(bytes); bool cut = false;
                await Interrupted(link.Files.Upload("forgotten.bin", source, false, default, progress: p => { if (!cut && p.Completed >= 512 * 1024) { cut = true; link.Cut(); } }, resume: forgotten)); await link.Ended;
            }
            await using (var link = await Link.Open(root, store))
            { Check(await link.Files.Forget(forgotten, default)); Check(!forgotten.Available && !Directory.GetFiles(host, ".relaxdesk-*.partial").Any()); }

            await using var receiptState = new TransferResumeState();
            await using (var link = await Link.Open(root, store, "result"))
            { using var source = new MemoryStream(bytes); await Interrupted(link.Files.Upload("lost-result.bin", source, false, default, resume: receiptState)); await link.Ended; }
            Check(File.Exists(Path.Combine(host, "lost-result.bin")) && receiptState.Available);
            File.WriteAllBytes(Path.Combine(host, "lost-result.bin"), [9]);
            await using (var link = await Link.Open(root, store))
            { using var source = new MemoryStream(bytes); await link.Files.Upload("lost-result.bin", source, false, default, resume: receiptState); _ = await link.Files.List("", 0, default); Check(link.Files.UploadedBytes == 0 && File.ReadAllBytes(Path.Combine(host, "lost-result.bin")).SequenceEqual(new byte[] { 9 })); }
            await using var finalState = new TransferResumeState();
            await using (var link = await Link.Open(root, store, "complete"))
            { await Interrupted(link.Files.Download("uploaded.bin", size => localRoot.CreateUpload("lost-complete.bin", size, false), default, resume: finalState)); await link.Ended; }
            await using (var link = await Link.Open(root, store))
            { await link.Files.Download("uploaded.bin", size => localRoot.CreateUpload("lost-complete.bin", size, false), default, resume: finalState); _ = await link.Files.List("", 0, default); Check(link.Files.DownloadedBytes == 0 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(local, "lost-complete.bin")))) == digest); }
            foreach (string failure in new[] { "progress", "chunk-write" })
            {
                await using var cached = new TransferResumeState(immutableUploadSource: true); await using var immutable = localRoot.OpenRead("downloaded.bin");
                await using (var first = await Link.Open(root, store, failure)) { await Interrupted(first.Files.Upload("cached-" + failure + ".bin", immutable.Stream, false, default, resume: cached)); await first.Ended; }
                await using (var next = await Link.Open(root, store)) { await next.Files.Upload("cached-" + failure + ".bin", immutable.Stream, false, default, resume: cached); _ = await next.Files.List("", 0, default); Check(cached.LastPrefixReadBytes == 0 && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(host, "cached-" + failure + ".bin")))) == digest); }
            }
            await using var droppedChunk = new TransferResumeState();
            await using (var first = await Link.Open(root, store, "chunk")) { await Interrupted(first.Files.Download("uploaded.bin", size => localRoot.CreateUpload("dropped-chunk.bin", size, false), default, resume: droppedChunk)); await first.Ended; }
            await using (var next = await Link.Open(root, store)) { await next.Files.Download("uploaded.bin", size => localRoot.CreateUpload("dropped-chunk.bin", size, false), default, resume: droppedChunk); _ = await next.Files.List("", 0, default); Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(local, "dropped-chunk.bin")))) == digest); }
        }
        var clock = new Clock();
        await using (var store = new FileTransferResumeStore(host, clock))
        {
            string scope = await store.Scope(); var entry = await store.Begin("ticket.bin", 3, false, false); await entry.Upload!.Write(0, [1, 2], default); await store.Suspend(entry, true);
            string token = entry.Token; var resumed = await store.Resume(token, "ticket.bin", 3, false, false);
            Check(resumed.Token != token && resumed.Upload!.ReceivedBytes == 2); await store.Suspend(resumed, true);
            bool replay = false; try { await store.Resume(token, "ticket.bin", 3, false, false); } catch (TransferRejectedException e) when (e.Code == "resume-unavailable") { replay = true; }
            Check(replay);
            bool mismatch = false; try { await store.Resume(resumed.Token, "different.bin", 3, false, false); } catch (TransferRejectedException) { mismatch = true; }
            Check(mismatch);
            bool changedCase=false;try{await store.Resume(resumed.Token,"Ticket.bin",3,false,false);}catch(TransferRejectedException){changedCase=true;}Check(changedCase);
            clock.Advance(FileTransferResumeStore.Retention + TimeSpan.FromSeconds(1)); _ = await store.Scope();
            bool expired = false; try { await store.Resume(resumed.Token, "ticket.bin", 3, false, false); } catch (TransferRejectedException) { expired = true; }
            Check(expired && !Directory.GetFiles(host, ".relaxdesk-*.partial").Any());

            string owner = new('A', 64), otherOwner = new('B', 64);
            var owned = await store.Begin("owned.bin", 3, false, false, owner);
            await owned.Upload!.Write(0, [1, 2], default);
            await store.Suspend(owned, true);
            bool wrongOwner = false;
            try { await store.Resume(owned.Token, "owned.bin", 3, false, false, otherOwner); }
            catch (TransferRejectedException error) when (error.Code == "resume-unavailable") { wrongOwner = true; }
            Check(wrongOwner);
            bool wrongForget = false;
            try { await store.Forget(owned.Token, otherOwner); }
            catch (TransferRejectedException error) when (error.Code == "resume-unavailable") { wrongForget = true; }
            Check(wrongForget);
            var restored = await store.Resume(owned.Token, "owned.bin", 3, false, false, owner);
            Check(restored.Upload!.ReceivedBytes == 2);
            await store.Remove(restored);

            for (int i = 0; i < FileTransferResumeStore.MaximumEntries; i++) { var item = await store.Begin($"bounded-{i}.bin", 1, false, false); await store.Suspend(item, true); }
            bool bounded = false; try { await store.Begin("overflow.bin", 1, false, false); } catch (TransferRejectedException e) when (e.Code == "busy") { bounded = true; }
            Check(bounded);
            await store.Clear(); Check(!Directory.GetFiles(host, ".relaxdesk-*.partial").Any() && await store.Scope() != scope);

            // Lost upload result: a receipt reports the already committed result,
            // without replacing a destination that the local owner later changed.
            var receipt = await store.Begin("receipt.bin", 2, false, false); await receipt.Upload!.Write(0, [3, 4], default);
            string hash = Convert.ToHexString(SHA256.HashData(new byte[] { 3, 4 })); await receipt.Upload.Commit(hash, default); await receipt.Upload.DisposeAsync(); receipt.Upload = null; receipt.Committed = true; receipt.FinalHash = hash;
            await store.Suspend(receipt, true); File.WriteAllBytes(Path.Combine(host, "receipt.bin"), [9]);
            var known = await store.Resume(receipt.Token, "receipt.bin", 2, false, false); Check(known.Committed && known.FinalHash == hash && File.ReadAllBytes(Path.Combine(host, "receipt.bin")).SequenceEqual(new byte[] { 9 })); await store.Remove(known);
        }
        // A new directory object at the same path invalidates the old scope.
        string replace = Path.Combine(fixture, "replace"); Directory.CreateDirectory(replace);
        await using (var store = new FileTransferResumeStore(replace))
        {
            string old = await store.Scope(); var selected = new WindowsFileRoot(replace); Directory.Move(replace, replace + "-old"); Directory.CreateDirectory(replace);
            Check(!selected.SameIdentity() && await store.Scope() != old);
            bool rejected = false; try { selected.CreateUpload("wrong.bin", 1, false); } catch (IOException) { rejected = true; }
            Check(rejected && !Directory.EnumerateFileSystemEntries(replace).Any());
        }
        Check(!Directory.EnumerateFiles(fixture, ".relaxdesk-*.partial", SearchOption.AllDirectories).Any());
        Console.WriteLine($"PASS {count} actual file-resume contracts: real TCP cut and byte-saving upload/download, hashes, locked immutable source, changed prefix rejection, cancel cleanup, single-use rotated tickets, deterministic expiry, bounded cache, committed receipt, root-object replacement; generated fixtures={fixture}; no TLS/physical LAN claim");
    }
}
