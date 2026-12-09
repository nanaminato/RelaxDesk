using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Windows.Verification;

public static class ClipboardPullVerification
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadStream(nint stream, nint buffer, int length, out int read);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);

    public static async Task Run(string fixtures)
    {
        string folder = Path.Combine(Path.GetFullPath(fixtures), "pull-" + Guid.NewGuid().ToString("N"));
        string left = Path.Combine(folder, "A"), right = Path.Combine(folder, "B");
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(right);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            using var aToB = new TcpClient { NoDelay = true };
            using var bToA = new TcpClient { NoDelay = true };
            using var aSource = await Connect(aToB, stop.Token);
            using var bSource = await Connect(bToA, stop.Token);
            var a = new ClipboardFileSources();
            var b = new ClipboardFileSources();
            var gate = new AccessGate();
            gate.Approve([SessionCapabilities.ClipboardFiles, SessionCapabilities.FileTransfer]);
            ClipboardPasteProgress? sending = null;
            var serveA = new FileTransferServer(null, gate, fileSources: a).Run(aSource.GetStream(), stop.Token);
            var serveB = new FileTransferServer(null, gate, fileSources: b, pasteStarted: paste => Volatile.Write(ref sending, paste)).Run(bSource.GetStream(), stop.Token);
            await using var fromA = new FileTransferClient(aToB.GetStream(), stop.Token);
            await using var fromB = new FileTransferClient(bToA.GetStream(), stop.Token);
            try
            {
                await VerifyFailedHash(left, stop.Token);
                await RunSta(() =>
                {
                    VerifyDirection(a, left, right, fromA, gate, stop.Token, "A -> B");
                    VerifyDirection(b, right, left, fromB, gate, stop.Token, "B -> A", () => Volatile.Read(ref sending));
                }).WaitAsync(stop.Token);
                try
                {
                    await fromA.CreateDirectory("outside-scope", stop.Token);
                    throw new InvalidOperationException("Clipboard pull unexpectedly allowed a write");
                }
                catch (TransferRejectedException error) when (error.Code == "access-denied") { }
                gate.RevokeFeature(SessionCapabilities.ClipboardFiles);
                try
                {
                    await fromB.List(ClipboardFiles.LatestOfferPath, 0, stop.Token);
                    throw new InvalidOperationException("Clipboard pull remained accessible after revocation");
                }
                catch (TransferRejectedException error) when (error.Code == "access-denied") { }
            }
            finally
            {
                stop.Cancel();
                try { await Task.WhenAll(serveA, serveB); }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
        finally
        {
            foreach (string directory in new[] { left, right })
            {
                File.Delete(Path.Combine(directory, "剪贴板-80MiB.bin"));
                Directory.Delete(directory);
            }
            Directory.Delete(folder);
        }
    }

    private static async Task VerifyFailedHash(string directory, CancellationToken ct)
    {
        var spool = new ClipboardReadSpool(2);
        var root = new WindowsFileRoot(directory);
        await using var sink = spool.Attach(root.CreateUpload("invalid-hash.bin", 2, false, transient: true));
        await sink.Write(0, [1, 2], ct);
        byte[] buffer = new byte[1];
        if (spool.Read(0, buffer, 1) != 1 || buffer[0] != 1)
            throw new IOException("Available clipboard bytes could not be read");
        var finalRead = Task.Run(() => spool.Read(1, buffer, 1), ct);
        try
        {
            await sink.Commit(new string('0', 64), ct);
            throw new InvalidOperationException("Corrupt clipboard hash accepted");
        }
        catch (InvalidDataException error) { spool.Finish(error); }
        try
        {
            await finalRead.WaitAsync(ct);
            throw new InvalidOperationException("Final clipboard bytes were returned before hash verification");
        }
        catch (IOException) { }
        Console.WriteLine("PASS failed SHA-256 blocks delivery of the final range");
    }

    private static async Task<TcpClient> Connect(TcpClient sink, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            await sink.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            var source = await listener.AcceptTcpClientAsync(ct);
            source.NoDelay = true;
            return source;
        }
        finally { listener.Stop(); }
    }

    private static Task RunSta(Action test)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                VirtualFileClipboard.Initialize();
                try { test(); }
                finally { VirtualFileClipboard.OleUninitialize(); }
                result.SetResult();
            }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static void VerifyDirection(ClipboardFileSources source, string sourceDir, string destinationDir,
        FileTransferClient client, AccessGate gate, CancellationToken ct, string direction, Func<ClipboardPasteProgress?>? sender = null)
    {
        const int length = 80 * 1024 * 1024;
        string input = Path.Combine(sourceDir, "剪贴板-80MiB.bin");
        using (var file = File.Create(input))
        {
            var random = new Random(input.Length);
            byte[] buffer = new byte[1024 * 1024];
            for (int offset = 0; offset < length; offset += buffer.Length)
            {
                random.NextBytes(buffer);
                file.Write(buffer);
            }
        }

        var selection = source.Describe([input]);
        var diagnostics = new List<string>();
        ClipboardPasteProgress? receiver = null;
        var pull = new ClipboardFilePull(client, gate, ct, message => { lock (diagnostics) diagnostics.Add(message); },
            destinationDir, paste => Volatile.Write(ref receiver, paste));
        var clipboard = new VirtualFileClipboard(pull, selection);
        long before = client.DownloadedBytes;
        var descriptor = Format("FileGroupDescriptorW", TYMED.TYMED_HGLOBAL, -1);
        var contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
        if (clipboard.QueryGetData(ref descriptor) != 0 || clipboard.QueryGetData(ref contents) != 0)
            throw new IOException("Virtual file paste formats unavailable");

        var enumerator = clipboard.EnumFormatEtc(DATADIR.DATADIR_GET);
        try
        {
            FORMATETC[] formats = new FORMATETC[1];
            if (enumerator.Next(1, formats, new int[1]) != 0 || formats[0].cfFormat != descriptor.cfFormat)
                throw new IOException("Shell format enumeration did not expose the descriptor");
        }
        finally { Marshal.ReleaseComObject(enumerator); }

        clipboard.GetData(ref descriptor, out var metadata);
        try
        {
            nint pointer = GlobalLock(metadata.unionmember);
            if (pointer == 0) throw new IOException("Missing clipboard descriptor");
            try
            {
                byte[] bytes = new byte[596];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
                if (BinaryPrimitives.ReadInt32LittleEndian(bytes) != 1 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(68)) != 0 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(72)) != length ||
                    !System.Text.Encoding.Unicode.GetString(bytes.AsSpan(76)).StartsWith(Path.GetFileName(input) + "\0", StringComparison.Ordinal))
                    throw new IOException("Incorrect virtual file descriptor");
            }
            finally { GlobalUnlock(metadata.unionmember); }
        }
        finally { ReleaseStgMedium(ref metadata); }

        // Exercise the same progress object bound to the Viewer cancel button.
        Task CancelDuringTransfer(Func<ClipboardPasteProgress?> active, ClipboardPasteProgress? previous = null) => Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var paste = active();
                if (paste is not null && paste != previous && paste.Current is
                    { Bytes: >= 1024 * 1024, BytesPerSecond: > 0, State: ClipboardPasteProgress.Phase.Transferring })
                {
                    paste.Cancel();
                    return;
                }
                await Task.Delay(10, ct);
            }
        }, ct);

        nint identity = Marshal.GetIUnknownForObject(clipboard);
        try
        {
            Guid iid = typeof(IDataObjectAsyncCapability).GUID;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(identity, in iid, out nint capability));
            Marshal.Release(capability);
        }
        finally { Marshal.Release(identity); }
        clipboard.GetAsyncMode(out bool asyncEnabled);
        clipboard.StartOperation(0);
        clipboard.InOperation(out bool extracting);
        if (!asyncEnabled || !extracting || client.DownloadedBytes != before)
            throw new IOException("Shell async negotiation started file content before the first read");
        clipboard.GetData(ref contents, out var medium);
        try
        {
            var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
            stream.Stat(out var stat, 1);
            if (stat.cbSize != length || client.DownloadedBytes != before || diagnostics.Count > 0 ||
                Volatile.Read(ref receiver) is not null || sender?.Invoke() is not null)
                throw new IOException("Virtual file transferred before content was read");

            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[TransferLimits.ChunkBytes];
            nint vtable = Marshal.ReadIntPtr(medium.unionmember);
            var readStream = Marshal.GetDelegateForFunctionPointer<ReadStream>(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
            var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            int total = 0;
            try
            {
                while (true)
                {
                    Marshal.ThrowExceptionForHR(readStream(medium.unionmember, pinned.AddrOfPinnedObject(), buffer.Length, out int read));
                    if (read == 0) break;
                    total += read;
                    if (total == read)
                    {
                        if (client.DownloadedBytes - before >= length ||
                            clipboard.QueryGetData(ref descriptor) != 0)
                            throw new IOException("First read waited for the entire file or blocked other clipboard requests");
                        Console.WriteLine($"PASS {direction}: first {read} bytes returned in {elapsed.Elapsed.TotalMilliseconds:F0} ms with transfer still active");
                    }
                    digest.AppendData(buffer, 0, read);
                }
            }
            finally { pinned.Free(); }
            using var original = File.OpenRead(input);
            if (total != length || client.DownloadedBytes - before != length ||
                !digest.GetHashAndReset().SequenceEqual(SHA256.HashData(original)))
                throw new IOException("80 MiB virtual file did not match the source");
            Console.WriteLine($"PASS {direction}: 0 content bytes before first read, {total} matching bytes after read, {elapsed.Elapsed.TotalSeconds:F2}s");
        }
        finally { ReleaseStgMedium(ref medium); }

        clipboard.EndOperation(0, 0, 1);
        clipboard.InOperation(out bool stillExtracting);
        if (stillExtracting) throw new IOException("Shell async operation did not finish");

        var liveProgress = sender ?? (() => Volatile.Read(ref receiver));
        var originalProgress = liveProgress();
        if (originalProgress?.Current is not { State: ClipboardPasteProgress.Phase.Ready, Bytes: length })
            throw new IOException("Paste progress did not finish with the verified file size");

        before = client.DownloadedBytes;
        var existingSpools = Directory.EnumerateFiles(destinationDir, "*.partial").ToHashSet(StringComparer.OrdinalIgnoreCase);
        clipboard.GetData(ref contents, out medium);
        try
        {
            var cancelling = CancelDuringTransfer(liveProgress, originalProgress);
            var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
            try
            {
                var buffer = new byte[TransferLimits.ChunkBytes];
                for (int offset = 0; offset < length; offset += buffer.Length)
                    stream.Read(buffer, buffer.Length, 0);
                throw new InvalidOperationException("Cancelled paste returned the complete file");
            }
            catch (COMException) { }
            cancelling.GetAwaiter().GetResult();
        }
        finally { ReleaseStgMedium(ref medium); }
        if (liveProgress()?.Current.State != ClipboardPasteProgress.Phase.Cancelled ||
            client.DownloadedBytes - before is <= 0 or >= length ||
            Directory.EnumerateFiles(destinationDir, "*.partial").Any(path => !existingSpools.Contains(path)))
            throw new IOException("Paste cancellation did not stop and discard the partial transfer");
        if ((client.List(selection.Paths[0].Split('/')[0], 0, ct).GetAwaiter().GetResult()).Length != 1)
            throw new IOException("File channel failed after paste cancellation");
        Console.WriteLine($"PASS {direction}: live progress and speed, cancelled before completion, channel reusable");
    }

    private static FORMATETC Format(string name, TYMED medium, int index) => new()
    {
        cfFormat = unchecked((short)RegisterClipboardFormat(name)),
        dwAspect = DVASPECT.DVASPECT_CONTENT,
        tymed = medium,
        lindex = index
    };
}
