using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Windows.Verification;

public static class FileClipboardContracts
{
    private sealed class BaselineClipboard:IContentClipboard
    {
        public bool TryRead(ClipboardFormats formats,out ClipboardContentSnapshot snapshot)
        {
            snapshot=new(1,new(Clear:true));
            return true;
        }
        public bool TryWrite(ClipboardContent content,long expectedVersion,out long writtenVersion)
        {
            writtenVersion=expectedVersion;
            return false;
        }
        public void Dispose(){}
    }

    private sealed class Local(string[] selected):ILocalFileClipboard
    {
        public int Published;public long Version=1;public string[] Paths=selected;
        public Task<long> ClipboardVersion(CancellationToken ct){ct.ThrowIfCancellationRequested();return Task.FromResult(Version);}
        public Task<LocalClipboardFiles?> ReadFiles(CancellationToken ct){ct.ThrowIfCancellationRequested();return Task.FromResult<LocalClipboardFiles?>(new(Version,Paths.ToArray()));}
        public Task<bool> PublishFiles(string[] paths,long expected,CancellationToken ct){ct.ThrowIfCancellationRequested();if(expected!=Version)return Task.FromResult(false);Paths=ClipboardFileFormat.Decode(ClipboardFileFormat.Encode(paths));Published++;Version++;return Task.FromResult(true);}
    }

    private sealed class Publisher(WindowsFileRoot root):IFileClipboardPublisher
    {
        public int Published;public long Version=3;public ClipboardFiles? Files;
        public Task<long> ClipboardVersion(CancellationToken ct){ct.ThrowIfCancellationRequested();return Task.FromResult(Version);}
        public Task<bool> PrepareFiles(ClipboardFiles files,long expected,CancellationToken ct){ct.ThrowIfCancellationRequested();_=root.ResolveClipboard(files);if(Version!=expected)return Task.FromResult(false);Files=files.Own();Published++;Version++;return Task.FromResult(true);}
    }
    public static async Task Run(string directory)
    {
        int count=0;void Check(bool value){if(!value)throw new IOException($"Windows file clipboard contract {count+1} failed");count++;}
        void Reject(Action run){try{run();throw new InvalidOperationException("Unsafe clipboard input accepted");}catch(Exception error)when(error is IOException or InvalidDataException){count++;}}
        string fixtures=Path.Combine(Path.GetFullPath(directory),"contracts-"+Guid.NewGuid().ToString("N")),host=Path.Combine(fixtures,"host"),source=Path.Combine(fixtures,"source"),dest=Path.Combine(fixtures,"dest");
        Directory.CreateDirectory(host);Directory.CreateDirectory(Path.Combine(source,"空"));Directory.CreateDirectory(dest);File.WriteAllText(Path.Combine(host,"existing.txt"),"existing");File.WriteAllText(Path.Combine(source,"日本語.txt"),"file clipboard source");File.WriteAllBytes(Path.Combine(source,"empty"),[]);
        var root=new WindowsFileRoot(host);var paths=new[]{Path.Combine(source,"日本語.txt"),Path.Combine(source,"空")};byte[] encoded=ClipboardFileFormat.Encode(paths);
        Check(ClipboardFileFormat.Decode(encoded).SequenceEqual(paths));Check(BinaryPrimitives.ReadInt32LittleEndian(encoded)==20&&BinaryPrimitives.ReadInt32LittleEndian(encoded.AsSpan(16))==1);
        var wide=encoded.ToArray();BinaryPrimitives.WriteInt32LittleEndian(wide.AsSpan(16),-1);Check(ClipboardFileFormat.Decode(wide).SequenceEqual(paths));
        Reject(()=>ClipboardFileFormat.Decode(encoded[..^2]));var ansi=encoded.ToArray();BinaryPrimitives.WriteInt32LittleEndian(ansi.AsSpan(16),0);Reject(()=>ClipboardFileFormat.Decode(ansi));
        var offset=encoded.ToArray();BinaryPrimitives.WriteInt32LittleEndian(offset,21);Reject(()=>ClipboardFileFormat.Decode(offset));
        Reject(()=>ClipboardFileFormat.Encode(["C:\\bad:stream"]));Reject(()=>ClipboardFileFormat.Encode(["\\\\server\\share\\file"]));Reject(()=>ClipboardFileFormat.Encode([Path.GetPathRoot(source)!]));Reject(()=>ClipboardFileFormat.Encode(["relative.txt"]));Reject(()=>ClipboardFileFormat.Encode([paths[0],paths[0]]));
        var described=root.DescribeClipboard([Path.Combine(host,"existing.txt")]);Check(described.Paths is["existing.txt"]&&root.ResolveClipboard(described).Single()==Path.Combine(host,"existing.txt"));Reject(()=>root.DescribeClipboard(paths));Reject(()=>root.ResolveClipboard(new(["../escape"])));
        var sources=new ClipboardFileSources();
        var offered=sources.Describe(paths);
        string offerId=offered.Paths[0].Split('/')[0];
        Check(sources.List(offerId,0).Select(entry=>entry.Path).SequenceEqual(offered.Paths));
        await using(var selected=sources.OpenRead(offered.Paths[0]))Check(selected.Stream.Length>0);
        Reject(()=>sources.OpenRead(offerId+"/empty"));
        Reject(()=>sources.List(offerId+"/../source",0));
        var newer=sources.Describe(paths);
        await using(var retained=sources.OpenRead(offered.Paths[0]))Check(retained.Stream.Length>0);
        Check(sources.List(offerId,0).Length>0);
        sources.Clear();Reject(()=>sources.OpenRead(offered.Paths[0]));Reject(()=>sources.OpenRead(newer.Paths[0]));
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));using var viewer=new TcpClient();var accepting=listener.AcceptTcpClientAsync(timeout.Token);await viewer.ConnectAsync((IPEndPoint)listener.LocalEndpoint,timeout.Token);using var server=await accepting;listener.Stop();
        var gate=new AccessGate();gate.Approve([SessionCapabilities.FileTransfer,SessionCapabilities.ClipboardFiles]);var publisher=new Publisher(root);
        var worker=new FileTransferServer(root,gate,clipboardPublisher:_=>Task.FromResult<IFileClipboardPublisher?>(publisher)).Run(server.GetStream(),timeout.Token);
        await using var client=new FileTransferClient(viewer.GetStream(),timeout.Token,64*1024,supportsClipboardFiles:true);await using var queue=new FileTransferQueue(client,timeout.Token);
        try
        {
            long version=await client.ClipboardVersion(timeout.Token);Check(version==3);
            try{await client.PrepareClipboard(described,version+1,timeout.Token);throw new InvalidOperationException("Changed clipboard overwritten");}catch(TransferRejectedException error){Check(error.Code=="clipboard-changed"&&publisher.Published==0);}
            _=await client.List("",0,timeout.Token);await client.PrepareClipboard(described,version,timeout.Token);Check(publisher.Published==1);
            gate.RevokeFeature(SessionCapabilities.ClipboardFiles);try{await client.ClipboardVersion(timeout.Token);throw new InvalidOperationException("Unauthorized clipboard version read");}catch(TransferRejectedException error){Check(error.Code=="access-denied");}
            Check((await client.List("",0,timeout.Token)).Length==1);gate.Approve([SessionCapabilities.FileTransfer,SessionCapabilities.ClipboardFiles]);
            var local=new Local([source]);var flow=new FileClipboardTransfer(client,queue,local,()=>ClipboardFormats.Granted(gate).Files);
            await flow.Upload(new(local.Version,[source]),timeout.Token);Check(publisher.Published==2&&publisher.Files is not null);Check(File.ReadAllText(Path.Combine(root.ResolveClipboard(publisher.Files!).Single(),"日本語.txt"))=="file clipboard source");
            await flow.Download(publisher.Files!,dest,timeout.Token);Check(local.Published==1&&File.ReadAllText(Path.Combine(local.Paths.Single(),"日本語.txt"))=="file clipboard source");Check(Directory.Exists(Path.Combine(local.Paths.Single(),"空")));
            long downloaded=client.DownloadedBytes;await flow.PrepareLocal(timeout.Token);Check(local.Published==2&&client.DownloadedBytes==downloaded);
            string large=Path.Combine(fixtures,"large.bin");File.WriteAllBytes(large,new byte[8*1024*1024]);local.Paths=[large];local.Version++;using var cancel=new CancellationTokenSource();int before=publisher.Published;
            var copying=flow.Upload(new(local.Version,[large]),cancel.Token);
            while(!queue.Snapshot().Any(job=>job.Name=="large.bin"&&job.CompletedBytes>0))await Task.Delay(10,timeout.Token);
            cancel.Cancel();try{await copying;throw new InvalidOperationException("Cancelled copy completed");}catch(OperationCanceledException){count++;}
            while(queue.Busy)await Task.Delay(10,timeout.Token);Check(publisher.Published==before);Check(queue.Snapshot().Any(job=>job.Name=="large.bin"&&job.State==TransferJobState.Cancelled));
        }
        finally{timeout.Cancel();viewer.Close();server.Close();try{await worker;}catch(Exception error)when(error is IOException or OperationCanceledException or ObjectDisposedException){} }
        await VerifyAutomaticClipboard(root,source,dest,sources);
        string moved=host+"-moved";Directory.Move(host,moved);Directory.CreateDirectory(host);File.WriteAllText(Path.Combine(host,"existing.txt"),"replacement");Reject(()=>root.ResolveClipboard(described));
        Console.WriteLine($"PASS {count} actual Windows file clipboard contracts: Unicode DROPFILES/termination/bounds, scoped path/root identity, real TCP transfer/metadata acknowledgement, changed/revoked clipboard, recursive/empty files, local CF_HDROP buffer after commits, cancellation never publishes; generated fixtures={fixtures}; no system clipboard or Explorer paste");
    }

    private static async Task VerifyAutomaticClipboard(WindowsFileRoot root,string source,string destination,ClipboardFileSources sources)
    {
        static async Task Reject(Func<Task> operation)
        {
            try{await operation();throw new InvalidOperationException("File outside the session scope was accessible");}
            catch(TransferRejectedException error)when(error.Code=="access-denied"){}
        }
        string file=Path.Combine(source,"日本語.txt");
        var offer=sources.Describe([source]);
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct=timeout.Token;
        using var viewer=new TcpClient();
        using var server=await Connect();
        async Task<TcpClient> Connect()
        {
            try
            {
                var accepting=listener.AcceptTcpClientAsync(ct);
                await viewer.ConnectAsync((IPEndPoint)listener.LocalEndpoint,ct);
                return await accepting;
            }
            finally{listener.Stop();}
        }
        var gate=new AccessGate();
        gate.Approve([SessionCapabilities.FileTransfer,SessionCapabilities.ClipboardFiles]);
        var publisher=new Publisher(root);
        var worker=new FileTransferServer(root,gate,clipboardPublisher:_=>Task.FromResult<IFileClipboardPublisher?>(publisher),
            fileSources:sources).Run(server.GetStream(),ct);
        await using var client=new FileTransferClient(viewer.GetStream(),ct,supportsClipboardFiles:true);
        await using var queue=new FileTransferQueue(client,ct);
        try
        {
            await Reject(()=>client.List("",0,ct));
            await Reject(()=>client.CreateDirectory("outside-stage",ct));
            await Reject(()=>client.PrepareClipboard(new(["existing.txt"]),publisher.Version,ct));
            var local=new Local([file]);
            var flow=new FileClipboardTransfer(client,queue,local,()=>ClipboardFormats.Granted(gate).Files);
            await flow.Upload(new(local.Version,[file]),ct);
            if(publisher.Published!=1||publisher.Files is null||
                File.ReadAllText(root.ResolveClipboard(publisher.Files).Single())!=File.ReadAllText(file))
                throw new IOException("Automatic upload did not publish completed bytes");
            try
            {
                await flow.Download(offer,destination,ct,local.Version+1);
                throw new InvalidOperationException("A stale clipboard version started a download");
            }
            catch(IOException) when(client.DownloadedBytes==0&&local.Published==0){}
            await flow.Download(offer,destination,ct,local.Version);
            if(local.Published!=1||File.ReadAllText(Path.Combine(local.Paths.Single(),"日本語.txt"))!=File.ReadAllText(file))
                throw new IOException("Copied folder outside staging did not publish completed bytes");
            sources.ClearLatest();
            if(await client.LatestClipboardOffer(ct) is not null)
                throw new IOException("Cleared clipboard still advertises a selection");

            // The rich channel sees EOF before the Host copies another file.
            // Keep the same file client, queue and authorization for the download.
            await using var rich=new ClipboardContentSession(new MemoryStream(),()=>new BaselineClipboard(),gate,ct,receiveFiles:false);
            if(!await rich.FileFallback.WaitAsync(ct)||rich.Completion.IsCompleted)
                throw new IOException("Rich clipboard EOF did not leave the file clipboard available");
            var afterEof=sources.Describe([file]);
            string? offerId=await client.LatestClipboardOffer(ct);
            if(offerId is null||offerId==offer.Paths[0].Split('/')[0])
                throw new IOException("File channel did not discover the new Host selection after EOF");
            var recovered=await client.ReadClipboardOffer(offerId,ct);
            if(!recovered.Paths.SequenceEqual(afterEof.Paths))
                throw new IOException("File channel returned the wrong selection after EOF");
            await flow.Download(recovered,destination,ct,local.Version);
            if(local.Published!=2||File.ReadAllText(local.Paths.Single())!=File.ReadAllText(file))
                throw new IOException("File copied after rich clipboard EOF did not publish matching bytes");

            const int largeSize = 80 * 1024 * 1024;
            string largeFile = Path.Combine(source, "clipboard-80MiB.bin");
            byte[] block = RandomNumberGenerator.GetBytes(1024 * 1024);
            using (var output = File.Create(largeFile))
                for (int written = 0; written < largeSize; written += block.Length)
                    output.Write(block);

            static byte[] HashFile(string path)
            {
                using var input = File.OpenRead(path);
                return SHA256.HashData(input);
            }
            byte[] expectedHash = HashFile(largeFile);
            local.Paths = [largeFile];
            local.Version++;
            long uploadedBefore = client.UploadedBytes, downloadedBefore = client.DownloadedBytes;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            await flow.Upload(new(local.Version, [largeFile]), ct);
            var uploadElapsed = elapsed.Elapsed;
            if (client.UploadedBytes - uploadedBefore != largeSize ||
                !HashFile(root.ResolveClipboard(publisher.Files!).Single()).SequenceEqual(expectedHash))
                throw new IOException("80 MiB clipboard upload did not preserve the file");

            var largeOffer = sources.Describe([largeFile]);
            elapsed.Restart();
            await flow.Download(largeOffer, destination, ct, local.Version);
            var downloadElapsed = elapsed.Elapsed;
            if (client.DownloadedBytes - downloadedBefore != largeSize ||
                !HashFile(local.Paths.Single()).SequenceEqual(expectedHash))
                throw new IOException("80 MiB clipboard download did not preserve the file");
            Console.WriteLine($"PASS 80 MiB clipboard file SHA-256 on TCP loopback: upload {uploadElapsed.TotalSeconds:F2}s, download {downloadElapsed.TotalSeconds:F2}s");

            string[] many=Enumerable.Range(0,TransferLimits.ListPage+1)
                .Select(index=>Path.Combine(source,$"page-{index}.txt")).ToArray();
            foreach(string path in many)File.WriteAllBytes(path,[]);
            var multipage=sources.Describe(many);
            string? multipageId=await client.LatestClipboardOffer(ct);
            if(multipageId is null||!(await client.ReadClipboardOffer(multipageId,ct)).Paths.SequenceEqual(multipage.Paths))
                throw new IOException("Clipboard offer lost entries across pages");
            gate.RevokeFeature(SessionCapabilities.ClipboardFiles);
            await Reject(()=>client.LatestClipboardOffer(ct));
            await Reject(()=>client.ReadClipboardOffer(offerId,ct));
            await Reject(()=>client.List(offer.Paths.Single(),0,ct));
        }
        finally
        {
            timeout.Cancel();
            viewer.Close();server.Close();
            try{await worker;}catch(Exception error)when(error is IOException or OperationCanceledException or ObjectDisposedException){}
        }
        Console.WriteLine("PASS clipboard-only server: staged upload, copied folder outside staging, session scope, Host file copy after rich-channel EOF, and live revocation");
        await VerifyDirectUploadAndConflicts(root, sources, Path.GetDirectoryName(source)!);
    }

    private static async Task VerifyDirectUploadAndConflicts(WindowsFileRoot root, ClipboardFileSources sources, string fixtures)
    {
        var store = new HostTransferDirectoryStore(Path.Combine(fixtures, "host-transfer-dir.json"));
        string customDir = Path.Combine(fixtures, "custom-transfers");
        store.SaveCustomDirectory(customDir);
        if (!string.Equals(store.ResolveEffectiveDirectory(), Path.GetFullPath(customDir), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Custom transfer directory did not persist");
        store.SaveCustomDirectory(null);
        if (store.LoadCustomDirectory() is not null)
            throw new IOException("Resetting transfer directory did not clear custom path");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken ct = timeout.Token;
        using var viewer = new TcpClient();
        var accepting = listener.AcceptTcpClientAsync(ct);
        await viewer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await accepting;
        listener.Stop();

        var gate = new AccessGate();
        gate.Approve([SessionCapabilities.FileTransfer, SessionCapabilities.ClipboardFiles]);
        var decisions = new Queue<UploadConflictResolution>([UploadConflictResolution.Reject, UploadConflictResolution.Rename, UploadConflictResolution.Overwrite]);
        var completed = new List<string>();
        var worker = new FileTransferServer(root, gate, fileSources: sources,
            resolveUploadConflict: (_, _) => Task.FromResult(decisions.Dequeue()),
            uploadCompleted: name => completed.Add(name)).Run(server.GetStream(), ct);
        await using var client = new FileTransferClient(viewer.GetStream(), ct, supportsClipboardFiles: true);
        try
        {
            using (var initial = new MemoryStream("v1"u8.ToArray()))
                await client.Upload("direct.txt", initial, overwrite: false, ct);
            if (completed is not ["direct.txt"]) throw new IOException("Direct upload completion callback did not fire");

            try
            {
                using var rejected = new MemoryStream("v2"u8.ToArray());
                await client.Upload("direct.txt", rejected, overwrite: false, ct);
                throw new InvalidOperationException("Rejected duplicate upload succeeded");
            }
            catch (TransferRejectedException error) when (error.Code == "cancelled") { }

            using (var renamed = new MemoryStream("v3"u8.ToArray()))
                await client.Upload("direct.txt", renamed, overwrite: false, ct);
            if (!completed.Contains("direct (1).txt")) throw new IOException("Renamed duplicate upload did not create direct (1).txt");

            using (var replaced = new MemoryStream("v4"u8.ToArray()))
                await client.Upload("direct.txt", replaced, overwrite: false, ct);

            await using var readOriginal = root.OpenRead("direct.txt");
            using var reader1 = new StreamReader(readOriginal.Stream);
            if (await reader1.ReadToEndAsync(ct) != "v4") throw new IOException("Overwrite conflict resolution did not replace file");

            await using var readRenamed = root.OpenRead("direct (1).txt");
            using var reader2 = new StreamReader(readRenamed.Stream);
            if (await reader2.ReadToEndAsync(ct) != "v3") throw new IOException("Renamed duplicate file contents mismatch");
        }
        finally
        {
            timeout.Cancel();
            viewer.Close();
            server.Close();
            try { await worker; } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        Console.WriteLine("PASS direct upload with clipboard sources enabled + duplicate conflict resolution (reject/rename/overwrite) + transfer directory store");
    }
}
