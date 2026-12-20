using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

// One listing per authenticated file channel. Only the entries returned to this
// client can become download roots. Refresh replaces the listing, never a pin.
internal sealed class TransferDirectoryBrowser(WindowsFileRoot root)
{
    string? directory;
    int next;
    TransferEntry[] entries = [];
    readonly Dictionary<string, (TransferEntry Entry, string Stamp)> listed = new(StringComparer.Ordinal);

    internal static bool Visible(string name, FileAttributes attributes) =>
        (attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0 &&
        !name.StartsWith("RelaxDesk-Clipboard-", StringComparison.OrdinalIgnoreCase);

    void ValidateDirectory(string path)
    {
        if (!root.SameIdentity()) throw new TransferRejectedException("access-denied");
        if (path.Length == 0) return;
        string current = root.Resolve("", true);
        foreach (string name in path.Split('/'))
        {
            current = Path.Combine(current, name);
            if (!Visible(name, File.GetAttributes(current))) throw new TransferRejectedException("path-denied");
        }
    }

    public TransferEntry[] List(string path, int offset, CancellationToken ct)
    {
        if (offset == 0)
        {
            directory = null;
            listed.Clear();
            entries = [];
            next = 0;
        }
        using var lease = WindowsFileRoot.DirectoryLease.Acquire(root.Resolve(path, true), false);
        ValidateDirectory(path);
        if (offset == 0)
        {
            entries = root.ListChildren(path, browsing: true).OrderByDescending(e => e.Directory).ToArray();
            directory = path;
        }
        if (directory != path || offset != listed.Count) throw new TransferRejectedException("source-changed");
        var page = new List<TransferEntry>();
        while (next < entries.Length && page.Count < TransferLimits.ListPage)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[next++];
            try
            {
                string stamp = CopiedTree.Stamp(root, entry.Path, entry.Directory);
                listed.Add(entry.Path, (entry, stamp));
                page.Add(entry);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Skip locked, linked or vanished items without disclosing their names.
            }
        }
        return page.ToArray();
    }

    public CopiedTree Pin(string path, CancellationToken ct)
    {
        if (directory == null || !listed.TryGetValue(path, out var item))
            throw new TransferRejectedException("path-denied");
        string parent = root.Resolve(directory, true);
        using var lease = WindowsFileRoot.DirectoryLease.Acquire(parent, false);
        ValidateDirectory(directory);
        var top = item.Entry with { Path = Path.GetFileName(path) };
        if (!Visible(top.Path, File.GetAttributes(root.Resolve(path)))) throw new TransferRejectedException("path-denied");
        return new CopiedTree(new WindowsFileRoot(parent), top, item.Stamp, ct, browsing: true);
    }
}
