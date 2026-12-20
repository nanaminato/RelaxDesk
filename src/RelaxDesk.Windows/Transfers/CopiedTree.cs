using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

// Keep an immutable, bounded manifest, not live file handles or an open-ended directory grant.
internal sealed class CopiedTree
{
    readonly WindowsFileRoot root;
    readonly Dictionary<string, string> stamps = new(StringComparer.Ordinal);
    public bool Browsing { get; }
    public TransferEntry[] Entries { get; }

    internal static string Stamp(WindowsFileRoot root, string name, bool directory)
    {
        if (directory)
        {
            using var lease = WindowsFileRoot.DirectoryLease.Acquire(root.Resolve(name), false);
            return WindowsFileRoot.Stamp(WindowsFileRoot.Information(lease.Last));
        }
        var file = root.OpenRead(name);
        try { return Stamp(file); }
        finally { file.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    static string Stamp(TransferReadFile file)
    {
        var info = WindowsFileRoot.Information(file.Stream.SafeFileHandle);
        return $"{WindowsFileRoot.Stamp(info)}:{info.Written.dwHighDateTime:X8}{info.Written.dwLowDateTime:X8}:{file.Stream.Length}";
    }

    public CopiedTree(WindowsFileRoot root, TransferEntry top, string expected, CancellationToken ct, bool browsing = false)
    {
        this.root = root;
        Browsing = browsing;
        using var topLease = top.Directory ? WindowsFileRoot.DirectoryLease.Acquire(root.Resolve(top.Path), false) : null;
        var items = new List<TransferEntry> { top };
        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = items[i];
            string stamp = Stamp(root, entry.Path, entry.Directory);
            if (i == 0 && stamp != expected) throw new TransferRejectedException("source-changed");
            if (entry.Directory)
            {
                using var lease = WindowsFileRoot.DirectoryLease.Acquire(root.Resolve(entry.Path), false);
                if (WindowsFileRoot.Stamp(WindowsFileRoot.Information(lease.Last)) != stamp)
                    throw new TransferRejectedException("source-changed");
                var children = root.ListChildren(entry.Path, strict: true, browsing: browsing);
                if (items.Count + children.Length > TransferPaths.MaximumEntries)
                    throw new TransferRejectedException("invalid-data");
                items.AddRange(children);
            }
            else stamps.Add(entry.Path, stamp);
        }
        Entries = items.ToArray();
    }

    public async Task<TransferReadFile> Open(string path)
    {
        if (!stamps.TryGetValue(path, out string? expected)) throw new TransferRejectedException("path-denied");
        var file = root.OpenRead(path);
        try
        {
            if (Stamp(file) != expected) throw new TransferRejectedException("source-changed");
            return file;
        }
        catch { await file.DisposeAsync(); throw; }
    }
}

public sealed partial class FileTransferResumeStore
{
    sealed record PinnedDownload(string Owner, CopiedTree Tree, DateTimeOffset Expires);
    readonly Dictionary<string, PinnedDownload> _pins = new(StringComparer.Ordinal);

    void PrunePins()
    {
        var now = _clock.GetUtcNow();
        foreach (string token in _pins.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
            _pins.Remove(token);
    }

    internal CopiedTree DownloadTree(string owner, string token, CopiedTree? added = null, bool allowBrowse = false)
    {
        if (string.IsNullOrEmpty(owner) || !_root.SameIdentity()) throw new TransferRejectedException("access-denied");
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PrunePins();
            var expires = _clock.GetUtcNow().AddHours(24);
            if (added != null)
            {
                if (added.Browsing && !allowBrowse) throw new TransferRejectedException("access-denied");
                if (_pins.Count >= 128 || _pins.Values.Sum(p => p.Tree.Entries.Length) + added.Entries.Length > 50000 ||
                    !_pins.TryAdd(token, new(owner, added, expires))) throw new TransferRejectedException("busy");
                return added;
            }
            if (!_pins.TryGetValue(token, out var pin) || pin.Owner != owner)
                throw new TransferRejectedException("resume-unavailable");
            if (pin.Tree.Browsing && !allowBrowse) throw new TransferRejectedException("access-denied");
            _pins[token] = pin with { Expires = expires };
            return pin.Tree;
        }
    }

    internal void ReleaseDownload(string owner, string token)
    {
        lock (_sync)
            if (_pins.TryGetValue(token, out var pin) && pin.Owner == owner) _pins.Remove(token);
    }
}
