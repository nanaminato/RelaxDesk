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
        public int Publications;
        public bool Changed;
        public Task<long> ClipboardVersion(CancellationToken ct) => Task.FromResult(42L);
        public Task<bool> PrepareFiles(ClipboardFiles files, long expectedVersion, CancellationToken ct)
        {
            if (Changed || expectedVersion != 42) return Task.FromResult(false);
            sources.Describe(root.ResolveClipboard(files));
            Publications++;
            return Task.FromResult(true);
        }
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
                await using var files = new DesktopFiles(client, token, () => ClipboardFormats.Granted(gate).Files, 32_000_000);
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
                publisher.Changed = true;
                try { await files.Send([source]); throw new IOException("Stale publication accepted"); }
                catch (TransferRejectedException error) when (error.Code == "clipboard-changed") { }
                files.SetBitrate(128_000);
                var pending = files.Send([source]);
                while (files.Status.Current is null && !pending.IsCompleted) await Task.Delay(10, token);
                files.Cancel();
                try { await pending; throw new IOException("Cancellation ignored"); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                if (publisher.Publications != 1) throw new IOException("Partial upload published");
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
