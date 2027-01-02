using System.IO.Pipes;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal static class DesktopFileContracts
{
    private sealed class Publisher(WindowsFileRoot root, ClipboardFileSources sources) : IFileClipboardPublisher
    {
        public int Publications, PublishedCount;
        public bool Changed;
        public Task<long> ClipboardVersion(CancellationToken ct) => Task.FromResult(42L);
        public Task<bool> PrepareFiles(ClipboardFiles files, long expectedVersion, CancellationToken ct)
        {
            if (Changed || expectedVersion != 42) return Task.FromResult(false);
            sources.Describe(root.ResolveClipboard(files));
            PublishedCount = files.Paths.Length;
            Publications++;
            return Task.FromResult(true);
        }
    }

    private sealed class LocalClipboard : ILocalFileClipboard
    {
        public bool Changed;
        public string[] Published = [];
        public Task<long> ClipboardVersion(CancellationToken ct) => Task.FromResult(73L);
        public Task<LocalClipboardFiles?> ReadFiles(CancellationToken ct) => throw new InvalidOperationException();
        public Task<bool> PublishFiles(string[] paths, long expectedVersion, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Changed || expectedVersion != 73) return Task.FromResult(false);
            Published = paths;
            return Task.FromResult(true);
        }
    }

    private static async Task CheckPull(string source, string destination, byte[] bytes, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var gate = new AccessGate();
        gate.Approve([SessionCapabilities.ClipboardFiles, SessionCapabilities.FileTransfer]);
        var sources = new ClipboardFileSources();
        var offer = sources.Describe([source]);
        var name = "RelaxDesk-Pull-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(token), client.ConnectAsync(token));
        var clipboard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<ClipboardPasteProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new TaskCompletionSource<ClipboardPasteProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serving = DesktopFiles.ServePull(server, sources, gate, lifetime.Token, clipboard.Task,
            paste => sent.TrySetResult(paste));
        try
        {
            await using var files = new DesktopFiles(client, lifetime.Token, () => ClipboardFormats.Granted(gate).Files, 32_000_000);
            int events = 0;
            var pull = files.CreatePull(gate, _ => Interlocked.Increment(ref events), destination, paste => received.TrySetResult(paste));
            var manifest = await pull.Describe(offer);
            if (events != 0 || Directory.EnumerateFileSystemEntries(destination).Any())
                throw new IOException("Clipboard listing transferred content");
            var item = manifest.Single(i => !i.Entry.Directory);
            var spool = pull.Open(item);
            var copy = new byte[bytes.Length];
            if (await Task.Run(() => spool.Read(0, copy, copy.Length)).WaitAsync(token) != bytes.Length ||
                !copy.SequenceEqual(bytes)) throw new IOException("Pull content mismatch");
            foreach (var started in new[] { sent, received })
            {
                var progress = await started.Task.WaitAsync(token);
                while (progress.Current.State is ClipboardPasteProgress.Phase.Transferring or ClipboardPasteProgress.Phase.Verifying)
                    await Task.Delay(10, token);
                if (progress.Current.State != ClipboardPasteProgress.Phase.Ready || progress.TotalBytes != bytes.Length)
                    throw new IOException("Clipboard paste progress mismatch");
            }
            Console.WriteLine("PASS sender and receiver paste progress");
            gate.RevokeFeature(SessionCapabilities.ClipboardFiles);
            try { await pull.Describe(offer); throw new InvalidOperationException("Revoked offer still accessible"); }
            catch (IOException) { }
            clipboard.SetResult();
            await serving.WaitAsync(token);
        }
        finally
        {
            lifetime.Cancel();
            await serving.WaitAsync(token);
        }
        if (sources.Latest().Length != 0) throw new IOException("Clipboard selection survived disconnect");
        Console.WriteLine("PASS desktop clipboard pull metadata, on-demand read, revocation and disconnect");
    }

    internal static async Task<int> Run()
    {
        var temp = Directory.CreateTempSubdirectory("RelaxDesk-Files-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            string source = temp.CreateSubdirectory("资料").FullName;
            Directory.CreateDirectory(Path.Combine(source, "empty"));
            byte[] bytes = new byte[132417];
            new Random(24).NextBytes(bytes);
            await File.WriteAllBytesAsync(Path.Combine(source, "内容.bin"), bytes, token);
            string destination = temp.CreateSubdirectory("received").FullName;
            await CheckPull(source, destination, bytes, token);
            var root = new WindowsFileRoot(temp.CreateSubdirectory("host").FullName);
            var sources = new ClipboardFileSources();
            var publisher = new Publisher(root, sources);
            var gate = new AccessGate();
            gate.Approve(SessionCapabilities.All);
            var host = new FileTransferServer(root, gate, clipboardPublisher: _ =>
                Task.FromResult<IFileClipboardPublisher?>(publisher), fileSources: sources);
            string name = "RelaxDesk-" + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Task.WhenAll(server.WaitForConnectionAsync(token), client.ConnectAsync(token));
            Task serving = host.Run(server, token);
            try
            {
                await using var files = new DesktopFiles(client, token, () => ClipboardFormats.Granted(gate).Files, 32_000_000, clipboardLimit: 129);
                var batch = Enumerable.Range(0, 130).Select(i => Path.Combine(temp.FullName, $"{i}.txt")).ToArray();
                foreach (var path in batch) File.WriteAllText(path, "test");
                try { await files.Send(batch); throw new IOException("Limit ignored"); }
                catch (InvalidDataException) { }
                if (publisher.Publications != 0) throw new IOException("Over-limit batch published");
                if (await files.Receive(destination) is not null) throw new IOException("Unexpected initial offer");
                try { await files.Send([source, source]); throw new IOException("Duplicate names accepted"); }
                catch (InvalidDataException) { }
                await files.Send([source + Path.DirectorySeparatorChar]);
                string? previous = null;
                for (int pass = 0; pass < 2; pass++)
                {
                    var saved = await files.Receive(destination) ?? throw new IOException("Missing offer");
                    var copy = Path.Combine(saved, "资料");
                    if (saved == previous || !Directory.Exists(Path.Combine(copy, "empty")) ||
                        !(await File.ReadAllBytesAsync(Path.Combine(copy, "内容.bin"), token)).SequenceEqual(bytes))
                        throw new IOException("Tree or content changed");
                    previous = saved;
                }
                var local = new LocalClipboard();
                var staged = await files.Receive(destination, local) ?? throw new IOException("No file staging");
                if (local.Published.Single() != Path.Combine(staged, "资料") ||
                    !File.Exists(Path.Combine(local.Published.Single(), "内容.bin")))
                    throw new IOException("Wrong clipboard selection");
                local.Changed = true;
                try { await files.Receive(destination, local); throw new IOException("New clipboard overwritten"); }
                catch (TransferRejectedException error) when (error.Code == "local-clipboard-changed") { }
                Console.WriteLine("PASS protected folder staging, top-level selection and local clipboard race");
                await files.Send(batch[..129]);
                if (publisher.Publications != 2 || publisher.PublishedCount != 129)
                    throw new IOException("Custom clipboard limit not honored");
                var folder = await files.Receive(destination) ?? throw new IOException("Missing batch");
                if (Directory.GetFiles(folder).Length != 129) throw new IOException("Incomplete batch");
                Console.WriteLine("PASS clipboard limit, 129 files published and 130 rejected");
                publisher.Changed = true;
                try { await files.Send([source]); throw new IOException("Stale publication accepted"); }
                catch (TransferRejectedException error) when (error.Code == "clipboard-changed") { }
                files.SetBitrate(128_000);
                var pending = files.Send([source]);
                while (files.Status.Current is null && !pending.IsCompleted) await Task.Delay(10, token);
                files.Cancel();
                try { await pending; throw new IOException("Cancellation ignored"); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                if (publisher.Publications != 2) throw new IOException("Partial upload published");
                gate.RevokeFeature(SessionCapabilities.FileTransfer);
                try { await files.Receive(destination); throw new IOException("Revocation ignored"); }
                catch (InvalidOperationException) when (!files.Enabled) { }
            }
            finally
            {
                timeout.Cancel();
                try { await serving; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception error) when (FileTransferServer.IsTransportInterrupted(error) &&
                    error.InnerException is OperationCanceledException && token.IsCancellationRequested) { }
            }
            Console.WriteLine("PASS scoped file queue, Unicode tree, empty folder, bytes, repeat, clipboard conflict, cancellation and revocation");
            return 0;
        }
        finally { temp.Delete(true); }
    }
}
