using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Mobile.Media;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Smoke.Transfers;

// Real Windows clipboard selection and file server, with an in-memory phone store.
// The fixture never reads or changes the user's clipboard.
internal static class MobileDownloadSmoke
{
    sealed class Storage : IUploadSources, IResumableDownloadStore
    {
        public readonly Dictionary<string, byte[]> Saved = [];
        public int Discarded;
        public readonly HashSet<string> Folders = [];
        public readonly Dictionary<Guid, MemoryStream> Incomplete = [];
        public long ResumedAt;
        public void Recover(IReadOnlySet<Guid> active) { }
        public long? PendingLength(Guid id, int index) => Incomplete.GetValueOrDefault(id)?.Length;
        public void Discard(Guid id) => Incomplete.Remove(id);
        public void CreateDirectory(string relative) => Folders.Add(relative);
        public IPendingDownload Open(Guid id, int index, string relative, long length)
        {
            if (!Incomplete.TryGetValue(id, out var stream)) Incomplete[id] = stream = new MemoryStream();
            if (stream.Length > 0) ResumedAt = stream.Length;
            return new Partial(this, id, relative, stream);
        }
        sealed class Partial(Storage store, Guid id, string name, MemoryStream stream) : IPendingDownload
        {
            public Stream Output => stream;
            public SavedDownload Publish()
            {
                store.Saved.Add(name, stream.ToArray());
                store.Discard(id);
                return new(name, "content://media/" + name);
            }
            public void Dispose() { }
        }
        public Task<UploadSource> Open(TransferJob job, CancellationToken token) =>
            Task.FromResult(new UploadSource(new MemoryStream([7, 8, 9])));
        public void Release(TransferJob job, bool releaseGrant)
        {
            if (job.Download) throw new InvalidOperationException();
        }
        public IPendingDownload Create(string name, long length) => new Pending(this, name);
        sealed class Pending(Storage store, string name) : IPendingDownload
        {
            readonly MemoryStream output = new();
            public Stream Output => output;
            bool published;
            public SavedDownload Publish()
            {
                store.Saved.Add(name, output.ToArray());
                published = true;
                return new(name, "content://media/" + name);
            }
            public void Dispose()
            {
                if (!published) store.Discarded++;
                output.Dispose();
            }
        }
    }

    public static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("rd-mobile-transfer-");
        try
        {
            await Run(temp.FullName);
            await SendTo(Directory.CreateDirectory(Path.Combine(temp.FullName, "send-to")).FullName);
            await Browse(Directory.CreateDirectory(Path.Combine(temp.FullName, "browser")).FullName);
            await Resume(Directory.CreateDirectory(Path.Combine(temp.FullName, "resume")).FullName);
        }
        finally { temp.Delete(true); }
    }

    static async Task Run(string dir)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var phone = new TcpClient { NoDelay = true };
        await phone.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var pc = await listener.AcceptTcpClientAsync(ct);
        pc.NoDelay = true;
        var grant = new AccessGate();
        grant.Approve(SessionCapabilities.All);
        var offers = new ClipboardFileSources();
        string shared = Directory.CreateDirectory(Path.Combine(dir, "shared")).FullName;
        var host = new FileTransferServer(new WindowsFileRoot(shared), grant, fileSources: offers);
        var worker = host.Run(pc.GetStream(), ct);
        await using var client = new FileTransferClient(phone.GetStream(), ct, 1024 * 1024,
            supportsResume: true, supportsClipboardFiles: true);
        var store = new Storage();
        var jobs = new FileTransferManager(dir, store, store);
        int checks = 0;
        void Check(bool ok)
        {
            if (!ok) throw new InvalidOperationException($"Mobile transfer check {checks + 1}");
            checks++;
        }
        async Task Until(Func<TransferJob[], bool> test)
        {
            while (!test(jobs.Snapshot()))
            {
                if (worker.IsCompleted) await worker;
                await Task.Delay(10, ct);
            }
        }

        jobs.Attach("pc", client);
        try { await jobs.Preview(client, ct); Check(false); }
        catch (TransferRejectedException e) { Check(e.Code == "access-denied"); }
        jobs.Attach("pc", client, () => true);
        Check((await jobs.Preview(client, ct)).Files.Count == 0);

        string FileOf(string name, byte[] data)
        {
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, data);
            return path;
        }
        byte[] data = new byte[262147];
        new Random(42).NextBytes(data);
        string first = FileOf("鏂囨。.bin", data);
        string big = FileOf("big.bin", new byte[4194304]);
        string changed = FileOf("changed.bin", [1]);
        offers.Describe([first, shared, FileOf("empty.txt", []), big, changed]);
        var selection = await jobs.Preview(client, ct);
        Check(selection.FolderCount == 1 && selection.Files.Count == 4 && selection.Files[0].Length == data.Length);
        Check(jobs.Snapshot().Length == 0 && store.Saved.Count == 0);
        offers.Describe([FileOf("other.txt", [2])]);
        File.WriteAllBytes(changed, [1, 2]);
        jobs.EnqueueDownloads(selection, [0, 1, 2, 3]);
        jobs.Enqueue("pc", "test", "upload.bin");
        await Until(all => all.Any(j => j.Path == "big.bin" && j.Confirmed > 0));
        var active = jobs.Snapshot().Single(j => j.Path == "big.bin");
        Check(active.Download && active.Speed > 0 && !active.Durable);
        Check(!File.ReadAllText(Path.Combine(dir, "uploads.json")).Contains("RelaxDesk-Offer-"));
        var restart = new FileTransferManager(dir, store, store);
        restart.Resume(active.Id);
        Check(restart.Snapshot().Single(j => j.Id == active.Id) is { State: TransferState.Failed, Reason: "expired" });
        jobs.Cancel(active.Id);
        await Until(all => all.All(j => !j.Pending));
        Check(store.Saved.Count == 2 && store.Saved["鏂囨。.bin"].SequenceEqual(data) && store.Saved["empty.txt"].Length == 0);
        Check(store.Discarded == 1 && jobs.Snapshot().Single(j => j.Id == active.Id).State == TransferState.Cancelled);
        Check(jobs.Snapshot().Single(j => j.Path == "changed.bin").Reason == "source-changed");
        Check(File.ReadAllBytes(Path.Combine(shared, "upload.bin")).SequenceEqual(new byte[] { 7, 8, 9 }));
        Check(jobs.Snapshot().Count(j => j.Download && j.LocalUri != null) == 2);

        jobs.EnqueueDownloads(selection, [2, 0]);
        await Until(all => all.Any(j => j.Pending && j.Confirmed > 0));
        jobs.ExpireDownloads(client, "access-denied");
        await Until(_ => Volatile.Read(ref store.Discarded) == 2);
        Check(jobs.Snapshot().Count(j => j.Reason == "access-denied") == 2);
        jobs.Detach(client);
        try { jobs.EnqueueDownloads(selection, [0]); Check(false); }
        catch (TransferRejectedException e) { Check(e.Code == "access-denied"); }
        limit.Cancel();
        try { await worker; } catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
        Console.WriteLine($"PASS {checks} mobile clipboard download and shared upload queue checks over Windows loopback");
    }

    sealed class Link : IAsyncDisposable
    {
        readonly TcpClient phone = new() { NoDelay = true };
        readonly CancellationTokenSource stop = new();
        TcpClient pc = null!;
        Task worker = null!;
        public FileTransferClient Client = null!;

        public static async Task<Link> Start(FileTransferResumeStore store, ClipboardFileSources sources,
            string device, CancellationToken token, WindowsFileRoot? root = null, bool browse = false)
        {
            var link = new Link();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            await link.phone.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            link.pc = await listener.AcceptTcpClientAsync(token);
            link.pc.NoDelay = true;
            var grant = new AccessGate();
            grant.Approve(SessionCapabilities.All);
            var host = new FileTransferServer(root, grant, store, fileSources: sources, transferBrowse: browse,
                resumeOwner: device, clipboardDownloads: true);
            link.worker = host.Run(link.pc.GetStream(), link.stop.Token);
            link.Client = new FileTransferClient(link.phone.GetStream(), link.stop.Token, 1048576,
                supportsClipboardFiles: true, supportsClipboardDownload: true, supportsTransferBrowse: root != null);
            return link;
        }

        public void Cut() => pc.Dispose();

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            await Client.DisposeAsync();
            phone.Dispose();
            pc.Dispose();
            try { await worker; } catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            stop.Dispose();
        }
    }

    sealed class OfferClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static async Task SendTo(string dir)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        int checks = 0;
        void Check(bool ok)
        {
            if (!ok) throw new IOException($"Send To check {checks + 1}");
            checks++;
        }
        void Reject(Action action)
        {
            try { action(); }
            catch (Exception e) when (e is IOException or InvalidDataException) { Check(true); return; }
            throw new InvalidOperationException("Selection should be unavailable");
        }
        var clock = new OfferClock();
        var offers = new ClipboardFileSources(clock: clock);
        string source = Directory.CreateDirectory(Path.Combine(dir, "outgoing")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(source, "folder")).FullName;
        string file = Path.Combine(source, "a file.txt");
        File.WriteAllBytes(file, [7, 8, 9]);
        File.WriteAllBytes(Path.Combine(folder, "item.bin"), [1, 2]);
        offers.Describe([file]);
        string latest = offers.Latest().Single().Path;
        Reject(() => offers.SendTo([]));
        Reject(() => offers.SendTo(["relative.txt"]));
        Reject(() => offers.SendTo(Enumerable.Repeat(file, 65).ToArray()));
        string id = offers.SendTo([file, folder]);
        var notice = new Packet(SendToProtocol.OfferKind, 2, Text: id);
        Check(SendToProtocol.Valid(notice));
        Check(!SendToProtocol.Valid(notice with { Text = file }));
        Check(!SendToProtocol.Valid(notice with { Sequence = 65 }));
        Check(!SendToProtocol.Valid(notice with { Width = 1 }));
        Check(offers.Latest().Single().Path == latest);
        for (int i = 0; i < 12; i++) offers.Describe([file]);
        Check(offers.List(id, 0).Length == 2);
        Reject(() => offers.OpenRead(id + "/a file.txt"));
        Reject(() => offers.List(id + "/folder", 0));
        Reject(() => new ClipboardFileSources().List(id, 0));

        await using var store = new FileTransferResumeStore(dir);
        await using var link = await Link.Start(store, offers, "phone", ct);
        var phone = new Storage();
        var jobs = new FileTransferManager(dir, phone, phone);
        jobs.Attach("host", link.Client, () => true);
        var selection = await jobs.Preview(link.Client, ct, id);
        Check(selection.Files.Count == 2 && selection.Files[1].Directory);
        Check(jobs.Snapshot().Length == 0 && phone.Saved.Count == 0);
        await jobs.EnqueueDownloadsAsync(selection, [0, 1], ct);
        for (int i = 0; i < SendToProtocol.MaximumOffers; i++) offers.SendTo([file]);
        Reject(() => offers.List(id, 0));
        string other = offers.SendTo([folder]);
        clock.Now += SendToProtocol.Lifetime;
        Reject(() => offers.List(other, 0));
        while (jobs.Snapshot().Any(job => job.Pending)) await Task.Delay(10, ct);
        Check(jobs.Snapshot().All(job => job.FromSendTo && job.Durable && job.State == TransferState.Completed));
        Check(phone.Saved["a file.txt"].SequenceEqual(new byte[] { 7, 8, 9 }));
        Check(phone.Saved["folder/item.bin"].SequenceEqual(new byte[] { 1, 2 }));
        string after = offers.SendTo([file]);
        offers.Clear();
        Reject(() => offers.List(after, 0));
        jobs.Detach(link.Client);
        Console.WriteLine($"PASS {checks} Send To selection, isolation, consent, expiry and pinned queue checks");
    }

    static async Task Browse(string dir)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        int checks = 0;
        void Check(bool ok)
        {
            if (!ok) throw new IOException($"Transfer browser check {checks + 1}");
            checks++;
        }
        async Task Reject(Func<Task> action, string reason)
        {
            try { await action(); Check(false); }
            catch (TransferRejectedException e) { Check(e.Code == reason); }
        }

        foreach (string path in new[] { "../outside", "C:/Windows", @"subolder", ".relaxdesk-temp", "/absolute" })
        {
            try { FileDataProtocol.Validate(new("browse-list", Guid.NewGuid().ToString("N"), 1, path)); Check(false); }
            catch (InvalidDataException) { Check(true); }
        }

        string shared = Directory.CreateDirectory(Path.Combine(dir, "shared")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(shared, "资料", "sub")).FullName;
        string single = Path.Combine(shared, "资料", "one.bin");
        File.WriteAllBytes(single, [1]);
        File.WriteAllBytes(Path.Combine(nested, "two.bin"), [2]);
        File.WriteAllBytes(Path.Combine(nested, ".relaxdesk-temp"), [3]);
        Directory.CreateDirectory(Path.Combine(nested, "RelaxDesk-Clipboard-test"));
        Directory.CreateDirectory(Path.Combine(shared, "RelaxDesk-Clipboard-test"));
        File.WriteAllBytes(Path.Combine(shared, "hidden"), [4]);
        File.SetAttributes(Path.Combine(shared, "hidden"), FileAttributes.Hidden);
        for (int i = 0; i < 67; i++) File.WriteAllBytes(Path.Combine(shared, $"{i}.txt"), [(byte)i]);
        var root = new WindowsFileRoot(shared);
        var offers = new ClipboardFileSources();
        await using var disabled = new FileTransferResumeStore(shared);
        await using var denied = await Link.Start(disabled, offers, "device", ct, root, true);
        await Reject(() => denied.Client.Browse("", ct), "access-denied");
        await using var store = new FileTransferResumeStore(shared, browseScope: root.Scope);
        await using var legacy = await Link.Start(store, offers, "device", ct, root);
        await Reject(() => legacy.Client.Browse("", ct), "access-denied");
        await using var live = await Link.Start(store, offers, "device", ct, root, true);
        var client = live.Client;
        var storage = new Storage();
        var queue = new FileTransferManager(dir, storage, storage);
        queue.Attach("host", client, () => true);
        var page = await queue.Browse(client, "", ct);
        Check(page.Files.Count == 68 && page.Files[0].Path == "资料" && page.Files[0].Directory);
        Check(!page.Files.Any(e => e.Path.Contains("Clipboard") || e.Path == "hidden"));
        string token = new('A', 64);
        await Reject(() => client.PinDownload(new("资料/one.bin", false, 1), token, ct, true), "path-denied");
        await Reject(() => client.Browse("RelaxDesk-Clipboard-test", ct), "path-denied");
        await Reject(() => client.PinDownload(page.Files[0], token, ct, true), "path-denied");
        var selection = await queue.Browse(client, "资料", ct);
        Check(selection.Files.Count == 2 && selection.Files[1].Path == "资料/one.bin");
        File.WriteAllBytes(single, [1, 2]);
        await Reject(() => queue.EnqueueDownloadsAsync(selection, [0, 1], ct), "source-changed");
        Check(queue.Snapshot().Length == 0);
        selection = await queue.Browse(client, "资料", ct);
        Check(selection.Files[1].Length == 2);
        await client.PinDownload(selection.Files[1], token, ct, true);
        await Reject(() => legacy.Client.Download("one.bin", _ => throw new InvalidOperationException(), ct,
            checkpoint: new(token, 0, new string('0', 64))), "access-denied");
        await queue.EnqueueDownloadsAsync(selection, [0, 1], ct);
        await queue.Browse(client, "", ct);
        while (queue.Snapshot().Any(job => job.Pending)) await Task.Delay(10, ct);
        Check(queue.Snapshot().Length == 2 && queue.Snapshot().All(job => job.State == TransferState.Completed));
        Check(storage.Saved.Count == 2 && storage.Saved["sub/two.bin"].Single() == 2 && storage.Saved["one.bin"].Length == 2);
        Check(storage.Folders.SetEquals(["sub"]));
        Check(queue.Snapshot().All(job => job.FromBrowser && job.Durable));
        queue.Detach(client);
        Directory.Move(shared, shared + "-old");
        Directory.CreateDirectory(shared);
        await store.Scope();
        Check(!store.AllowsBrowsing(new WindowsFileRoot(shared)));
        await Reject(() => client.Browse("", ct), "access-denied");
        Console.WriteLine($"PASS {checks} transfer folder browsing, authorization, pagination and queue checks");
    }

    static async Task Resume(string dir)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var storage = new Storage();
        var offers = new ClipboardFileSources();
        await using var pins = new FileTransferResumeStore(dir);
        await using var first = await Link.Start(pins, offers, "device", ct);
        var queue = new FileTransferManager(dir, storage, storage);
        int count = 0;
        void Check(bool ok)
        {
            if (!ok) throw new IOException($"Pinned download check {count + 1}");
            count++;
        }
        async Task Until(Func<TransferJob[], bool> done)
        {
            while (!done(queue.Snapshot()))
            {
                if (queue.Snapshot().FirstOrDefault(j => j.State == TransferState.Failed) is { } failure)
                    throw new IOException($"{failure.Path} failed: {failure.Reason}");
                await Task.Delay(10, ct);
            }
        }

        var folder = Directory.CreateDirectory(Path.Combine(dir, "资料")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "nested", "empty"));
        for (int i = 0; i < 66; i++) File.WriteAllBytes(Path.Combine(folder, "nested", $"{i}.txt"), [(byte)i]);
        byte[] payload = new byte[3145731];
        new Random(32).NextBytes(payload);
        string large = Path.Combine(folder, "large.bin");
        File.WriteAllBytes(large, payload);
        queue.Attach("host", first.Client, () => true);
        offers.Describe([folder]);
        var preview = await queue.Preview(first.Client, ct);
        Check(preview.Files.Single().Directory);
        await queue.EnqueueDownloadsAsync(preview, [0], ct);
        await Until(all => all.Single().Confirmed > 0);
        var tree = queue.Snapshot().Single();
        Check(tree.Folder && tree.Durable && tree.Length == payload.Length + 66);
        var extra = Path.Combine(dir, "added.txt");
        File.WriteAllText(extra, "new");
        for (int i = 0; i < 12; i++) offers.Describe([extra]);
        File.WriteAllText(Path.Combine(folder, "late.txt"), "not selected");
        await queue.EnqueueDownloadsAsync(await queue.Preview(first.Client, ct), [0], ct);
        Check(queue.Snapshot().Length == 2);
        Check(queue.Snapshot().Single(j => j.Id == tree.Id).Confirmed < payload.Length);
        await Until(all => all.Any(j => j.Id == tree.Id && j.State == TransferState.Running && j.Confirmed >= 524288));
        queue.Pause(tree.Id);
        await Until(all => all.Any(j => j.Path == "added.txt" && j.State == TransferState.Completed));
        await first.Client.LatestClipboardOffer(ct, waitForChannel: true);
        queue.Detach(first.Client);
        var partial = storage.Incomplete[tree.Id];
        Check(partial.Length > 0 && partial.Length < payload.Length);
        offers.Clear();
        queue = new FileTransferManager(dir, storage, storage);
        await using var other = await Link.Start(pins, offers, "other-device", ct);
        try
        {
            await other.Client.Download("资料/large.bin", _ => throw new InvalidOperationException(), ct,
                checkpoint: new(tree.Credential, 0, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([]))));
            Check(false);
        }
        catch (TransferRejectedException error) { Check(error.Code == "resume-unavailable"); }
        await using var next = await Link.Start(pins, offers, "device", ct);
        async Task RejectOpen(string path, long offset, string reason)
        {
            try
            {
                await next.Client.Download(path, _ => throw new InvalidOperationException(), ct,
                    checkpoint: new(tree.Credential, offset, new string('0', 64)));
                Check(false);
            }
            catch (TransferRejectedException error) { Check(error.Code == reason); }
        }
        await RejectOpen("资料/late.txt", 0, "path-denied");
        await RejectOpen("资料/large.bin", 1024, "source-changed");
        queue.Attach("host", next.Client, () => true);
        Check(queue.Snapshot().Single(j => j.Id == tree.Id).State == TransferState.Paused);
        Check(queue.Snapshot().Single(j => j.Id == tree.Id).Confirmed == partial.Length);
        long checkpoint = partial.Length;
        queue.Resume(tree.Id);
        await Until(all => all.Single(j => j.Id == tree.Id).Confirmed > checkpoint);
        Console.WriteLine($"Mobile folder resumed at {storage.ResumedAt} bytes (saved {checkpoint})");
        Check(storage.ResumedAt == checkpoint);
        next.Cut();
        await Until(all => all.Single(j => j.Id == tree.Id).State == TransferState.Waiting);
        queue.Detach(next.Client);
        checkpoint = partial.Length;
        await using var recovered = await Link.Start(pins, offers, "device", ct);
        queue.Attach("host", recovered.Client, () => true);
        await Until(all => all.All(j => !j.Pending));
        Check(storage.ResumedAt == checkpoint && recovered.Client.DownloadedBytes == payload.Length - checkpoint + 66);
        Check(storage.Saved["资料/large.bin"].SequenceEqual(payload) && storage.Saved.Count == 68);
        Check(storage.Folders.Contains("资料/nested/empty") && !storage.Saved.ContainsKey("资料/late.txt"));
        Check(storage.Incomplete.Count == 0);
        var client = recovered.Client;
        offers.Describe([large]);
        await queue.EnqueueDownloadsAsync(await queue.Preview(client, ct), [0], ct);
        await Until(all => all.Any(j => j.Path == "large.bin" && j.Confirmed > 0));
        var changed = queue.Snapshot().Single(j => j.Path == "large.bin");
        queue.Pause(changed.Id);
        await client.LatestClipboardOffer(ct, waitForChannel: true);
        File.Delete(large);
        File.WriteAllBytes(large, new byte[payload.Length]);
        queue.Resume(changed.Id);
        await Until(all => all.Single(j => j.Id == changed.Id).State == TransferState.Failed);
        Check(queue.Snapshot().Single(j => j.Id == changed.Id).Reason == "source-changed");
        queue.Cancel(changed.Id);
        Check(!storage.Incomplete.ContainsKey(changed.Id));
        Console.WriteLine($"PASS {count} pinned manifest, concurrent append, pause, cold restart, identity, disconnect and exact byte resume checks");
    }
}
