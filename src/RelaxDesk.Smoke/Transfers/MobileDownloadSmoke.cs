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
    sealed class Storage : IUploadSources, IDownloadStore
    {
        public readonly Dictionary<string, byte[]> Saved = [];
        public int Discarded;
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
        try { await Run(temp.FullName); }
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
        string first = FileOf("文档.bin", data);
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
        Check(store.Saved.Count == 2 && store.Saved["文档.bin"].SequenceEqual(data) && store.Saved["empty.txt"].Length == 0);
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
}
