using RelaxDesk.Core;

namespace RelaxDesk.Windows;

// Both peers pull from the same scoped file protocol. Listing a selection
// never opens a file-content stream.
public sealed class ClipboardFilePull
{
    internal sealed record Item(string Name, TransferEntry Entry);

    readonly FileTransferClient client;
    readonly AccessGate gate;
    readonly CancellationToken lifetime;
    readonly Action<string> diagnostic;
    readonly string stagingDirectory;
    readonly Action<ClipboardPasteProgress>? pasteStarted;
    readonly List<WeakReference<ClipboardReadSpool>> openFiles = [];

    public ClipboardFilePull(FileTransferClient client, AccessGate gate, CancellationToken lifetime,
        Action<string> diagnostic, string? stagingDirectory = null, Action<ClipboardPasteProgress>? pasteStarted = null)
    {
        this.client = client;
        this.gate = gate;
        this.lifetime = lifetime;
        this.diagnostic = diagnostic;
        this.pasteStarted = pasteStarted;
        this.stagingDirectory = stagingDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "Clipboard");
        lifetime.Register(CloseFiles);
    }

    void CloseFiles()
    {
        lock (openFiles)
        {
            foreach (var reference in openFiles)
                if (reference.TryGetTarget(out var stream))
                    try { stream.Finish(new OperationCanceledException(lifetime)); }
                    catch (IOException error) { diagnostic($"clipboard_paste_cleanup_failed reason={error.GetType().Name}"); }
            openFiles.Clear();
        }
    }

    internal void Check()
    {
        lifetime.ThrowIfCancellationRequested();
        if (!ClipboardFormats.Granted(gate).Files || !client.Active)
            throw new IOException("Clipboard file permission or channel unavailable");
    }

    internal static bool ValidOffer(ClipboardFiles files)
    {
        if (!ClipboardFiles.Valid(files)) return false;
        string id = files.Paths[0].Split('/')[0];
        return ClipboardFiles.IsOfferId(id) && files.Paths.All(path =>
            path.StartsWith(id + "/", StringComparison.Ordinal) && !path.AsSpan(id.Length + 1).Contains('/'));
    }

    internal async Task<Item[]> Describe(ClipboardFiles files)
    {
        if (!ValidOffer(files)) throw new InvalidDataException("Invalid clipboard pull offer");
        string root = files.Paths[0].Split('/')[0];
        var selected = files.Paths.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Item>();
        await List(root);
        if (selected.Count != 0) throw new IOException("Clipboard selection is no longer available");
        return items.ToArray();

        async Task List(string parent)
        {
            for (int offset = 0; offset < TransferPaths.MaximumEntries; offset += TransferLimits.ListPage)
            {
                Check();
                var entries = await client.List(parent, offset, lifetime).ConfigureAwait(false);
                foreach (var entry in entries)
                {
                    if (!entry.Path.StartsWith(parent + "/", StringComparison.Ordinal) ||
                        entry.Path.AsSpan(parent.Length + 1).Contains('/') ||
                        TransferPaths.Relative(entry.Path) != entry.Path)
                        throw new InvalidDataException("Invalid clipboard child path");
                    if (parent == root && !selected.Remove(entry.Path)) continue;
                    string name = entry.Path[(root.Length + 1)..];
                    if (name.Length >= 260 || items.Count >= TransferPaths.MaximumEntries || !seen.Add(name))
                        throw new InvalidDataException("Invalid or oversized clipboard file manifest");
                    items.Add(new(name.Replace('/', '\\'), entry));
                    if (entry.Directory) await List(entry.Path).ConfigureAwait(false);
                }
                if (entries.Length < TransferLimits.ListPage) return;
            }
            throw new InvalidDataException("Clipboard directory exceeds the listing limit");
        }
    }

    internal ClipboardReadSpool Open(Item item)
    {
        var spool = new ClipboardReadSpool(item.Entry.Length);
        lock (openFiles)
        {
            Check();
            openFiles.RemoveAll(reference => !reference.TryGetTarget(out _));
            openFiles.Add(new(spool));
        }
        _ = Task.Run(() => Download(item, spool));
        return spool;
    }

    async Task Download(Item item, ClipboardReadSpool spool)
    {
        var paste = new ClipboardPasteProgress(item.Name, item.Entry.Length);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            Check();
            pasteStarted?.Invoke(paste);
            diagnostic($"clipboard_paste_start bytes={item.Entry.Length}");
            Directory.CreateDirectory(stagingDirectory);
            var root = new WindowsFileRoot(stagingDirectory);
            string name = "Clipboard-Pull-" + Guid.NewGuid().ToString("N") + ".tmp";
            await client.Download(item.Entry.Path, length =>
            {
                Check();
                paste.CheckCancellation();
                if (length != item.Entry.Length) throw new TransferRejectedException("source-changed");
                var sink = root.CreateUpload(name, length, false, transient: true);
                try { return spool.Attach(sink); }
                catch { sink.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
            }, lifetime, progress: progress =>
            {
                Check();
                paste.CheckCancellation();
                paste.Report(progress.Completed, progress.BytesPerSecond);
                if (progress.Completed == progress.Total) paste.Finish(ClipboardPasteProgress.Phase.Verifying);
            }).ConfigureAwait(false);
            Check();
            paste.Finish(ClipboardPasteProgress.Phase.Ready);
            spool.Finish();
            diagnostic($"clipboard_paste_complete bytes={item.Entry.Length} elapsed_ms={elapsed.ElapsedMilliseconds}");
        }
        catch (Exception error)
        {
            string reason = error is TransferRejectedException rejected ? rejected.Code : error.GetType().Name;
            paste.Finish(reason == "cancelled" || error is OperationCanceledException
                ? ClipboardPasteProgress.Phase.Cancelled : ClipboardPasteProgress.Phase.Failed);
            spool.Finish(error);
            diagnostic($"clipboard_paste_failed reason={reason}");
        }
    }
}
