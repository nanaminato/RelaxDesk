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
    readonly List<WeakReference<FileStream>> openFiles = [];

    public ClipboardFilePull(FileTransferClient client, AccessGate gate, CancellationToken lifetime,
        Action<string> diagnostic, string? stagingDirectory = null)
    {
        this.client = client;
        this.gate = gate;
        this.lifetime = lifetime;
        this.diagnostic = diagnostic;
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
                    try { stream.Dispose(); }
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

    internal async Task<Stream> Open(Item item)
    {
        Check();
        Directory.CreateDirectory(stagingDirectory);
        var root = new WindowsFileRoot(stagingDirectory);
        string name = "Clipboard-Pull-" + Guid.NewGuid().ToString("N") + ".tmp";
        string path = root.Resolve(name);
        bool committed = false;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        diagnostic($"clipboard_paste_start bytes={item.Entry.Length}");
        try
        {
            await client.Download(item.Entry.Path, length =>
            {
                Check();
                if (length != item.Entry.Length) throw new TransferRejectedException("source-changed");
                return root.CreateUpload(name, length, false);
            }, lifetime, progress: _ => Check()).ConfigureAwait(false);
            committed = true;
            FileStream stream;
            lock (openFiles)
            {
                Check();
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    64 * 1024, FileOptions.DeleteOnClose);
                openFiles.RemoveAll(reference => !reference.TryGetTarget(out _));
                openFiles.Add(new(stream));
            }
            diagnostic($"clipboard_paste_complete bytes={item.Entry.Length} elapsed_ms={elapsed.ElapsedMilliseconds}");
            return stream;
        }
        catch (Exception error)
        {
            if (committed)
                try { File.Delete(path); }
                catch (IOException cleanupError) { diagnostic($"clipboard_paste_cleanup_failed reason={cleanupError.GetType().Name}"); }
            string reason = error is TransferRejectedException rejected ? rejected.Code : error.GetType().Name;
            diagnostic($"clipboard_paste_failed reason={reason}");
            throw;
        }
    }
}
