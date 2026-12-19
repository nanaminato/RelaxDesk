using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Windows.Clipboard;

// Both peers pull from the same scoped file protocol. Listing a selection
// never opens a file-content stream.
public sealed class ClipboardFilePull
{
    internal sealed record Item(string Name, TransferEntry Entry);

    private readonly FileTransferClient _client;
    private readonly AccessGate _gate;
    private readonly CancellationToken _lifetime;
    private readonly Action<string> _diagnostic;
    private readonly string _stagingDirectory;
    private readonly Action<ClipboardPasteProgress>? _pasteStarted;
    private readonly Func<int>? _maxEntries;
    private readonly List<WeakReference<ClipboardReadSpool>> _openFiles = [];

    public ClipboardFilePull(FileTransferClient client, AccessGate gate, CancellationToken lifetime,
        Action<string> diagnostic, string? stagingDirectory = null, Action<ClipboardPasteProgress>? pasteStarted = null,
        Func<int>? maxEntries = null)
    {
        _client = client;
        _gate = gate;
        _lifetime = lifetime;
        _diagnostic = diagnostic;
        _pasteStarted = pasteStarted;
        _maxEntries = maxEntries;
        _stagingDirectory = stagingDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "Clipboard");
        lifetime.Register(CloseFiles);
    }

    private int MaxEntries() => _maxEntries is null ? ClipboardFiles.MaximumEntries : Math.Clamp(_maxEntries(), 1, ClipboardFiles.MaximumEntries);

    private void CloseFiles()
    {
        lock (_openFiles)
        {
            foreach (var reference in _openFiles)
                if (reference.TryGetTarget(out var stream))
                    try { stream.Finish(new OperationCanceledException(_lifetime)); }
                    catch (IOException error) { _diagnostic($"clipboard_paste_cleanup_failed reason={error.GetType().Name}"); }
            _openFiles.Clear();
        }
    }

    internal void Check()
    {
        _lifetime.ThrowIfCancellationRequested();
        if (!ClipboardFormats.Granted(_gate).Files || !_client.Active)
            throw new IOException("Clipboard file permission or channel unavailable");
    }

    internal static bool ValidOffer(ClipboardFiles files, int maxEntries = ClipboardFiles.MaximumEntries)
    {
        if (!ClipboardFiles.Valid(files, maxEntries)) return false;
        string id = files.Paths[0].Split('/')[0];
        return ClipboardFiles.IsOfferId(id) && files.Paths.All(path =>
            path.StartsWith(id + "/", StringComparison.Ordinal) && !path.AsSpan(id.Length + 1).Contains('/'));
    }

    internal async Task<Item[]> Describe(ClipboardFiles files)
    {
        if (!ValidOffer(files, MaxEntries())) throw new InvalidDataException("Invalid clipboard pull offer");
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
                var entries = await _client.List(parent, offset, _lifetime).ConfigureAwait(false);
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
        lock (_openFiles)
        {
            Check();
            _openFiles.RemoveAll(reference => !reference.TryGetTarget(out _));
            _openFiles.Add(new(spool));
        }
        _ = Task.Run(() => Download(item, spool));
        return spool;
    }

    private async Task Download(Item item, ClipboardReadSpool spool)
    {
        var paste = new ClipboardPasteProgress(item.Name, item.Entry.Length);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            Check();
            _pasteStarted?.Invoke(paste);
            _diagnostic($"clipboard_paste_start bytes={item.Entry.Length}");
            Directory.CreateDirectory(_stagingDirectory);
            var root = new WindowsFileRoot(_stagingDirectory);
            string name = "Clipboard-Pull-" + Guid.NewGuid().ToString("N") + ".tmp";
            await _client.Download(item.Entry.Path, length =>
            {
                Check();
                paste.CheckCancellation();
                if (length != item.Entry.Length) throw new TransferRejectedException("source-changed");
                var sink = root.CreateUpload(name, length, false, transient: true);
                try { return spool.Attach(sink); }
                catch { sink.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
            }, _lifetime, progress: progress =>
            {
                Check();
                paste.CheckCancellation();
                paste.Report(progress.Completed, progress.BytesPerSecond);
                if (progress.Completed == progress.Total) paste.Finish(ClipboardPasteProgress.Phase.Verifying);
            }).ConfigureAwait(false);
            Check();
            paste.Finish(ClipboardPasteProgress.Phase.Ready);
            spool.Finish();
            _diagnostic($"clipboard_paste_complete bytes={item.Entry.Length} elapsed_ms={elapsed.ElapsedMilliseconds}");
        }
        catch (Exception error)
        {
            string reason = error is TransferRejectedException rejected ? rejected.Code : error.GetType().Name;
            paste.Finish(reason == "cancelled" || error is OperationCanceledException
                ? ClipboardPasteProgress.Phase.Cancelled : ClipboardPasteProgress.Phase.Failed);
            spool.Finish(error);
            _diagnostic($"clipboard_paste_failed reason={reason}");
        }
    }
}
