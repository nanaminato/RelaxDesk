using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

// A session exposes only the files explicitly selected in Explorer and their descendants.
public sealed class ClipboardFileSources(Func<int>? maxEntries = null, TimeProvider? clock = null)
{
    private const string Prefix = "RelaxDesk-Offer-";
    private const int RetainedOffers = 8;

    private int MaxEntries() => maxEntries is null ? ClipboardFiles.MaximumEntries : Math.Clamp(maxEntries(), 1, ClipboardFiles.MaximumEntries);

    private sealed record Source(WindowsFileRoot Root, TransferEntry Entry, string Stamp);

    private sealed record Offer(string Id, Dictionary<string, Source> Sources);

    private readonly object _sync = new();
    private readonly List<Offer> _offers = [];
    private readonly List<(Offer Selection, DateTimeOffset Expires)> _sent = [];
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    private string? _latest;

    public TransferEntry[] Latest()
    {
        lock(_sync)return _latest is null?[]:[new(_latest,true,0)];
    }

    public void ClearLatest(){lock(_sync)_latest=null;}

    public static bool IsOfferPath(string path) => path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public ClipboardFiles Describe(string[] absolutePaths) => Describe(absolutePaths, sendTo: false);

    public string SendTo(string[] absolutePaths)
    {
        if (absolutePaths.Length is 0 or > SendToProtocol.MaximumItems ||
            absolutePaths.Any(path => string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)))
            throw new InvalidDataException("Invalid Explorer selection");
        return Describe(absolutePaths, sendTo: true).Paths[0].Split('/')[0];
    }

    private ClipboardFiles Describe(string[] absolutePaths, bool sendTo)
    {
        string id = Prefix + Guid.NewGuid().ToString("N");
        var sources = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in absolutePaths)
        {
            string full = Path.GetFullPath(path);
            string name = Path.GetFileName(full);
            var root = new WindowsFileRoot(Path.GetDirectoryName(full) ?? throw new IOException("Cannot copy a drive root"));
            _ = root.DescribeClipboard([full]);
            bool directory = Directory.Exists(full);
            long length = directory ? 0 : new FileInfo(full).Length;
            if (!sources.TryAdd(name, new(root, new(id + "/" + name, directory, length), CopiedTree.Stamp(root, name, directory))))
                throw new IOException("Copied entries must have distinct names");
        }
        var files = new ClipboardFiles(sources.Values.Select(source => source.Entry.Path).ToArray());
        if (!ClipboardFiles.Valid(files, MaxEntries())) throw new InvalidDataException("Invalid clipboard file list");
        lock (_sync)
        {
            if (sendTo)
            {
                _sent.RemoveAll(entry => entry.Expires <= Now);
                if (_sent.Count >= SendToProtocol.MaximumOffers) _sent.RemoveAt(0);
                _sent.Add((new Offer(id, sources), Now + SendToProtocol.Lifetime));
                return files;
            }
            // Keep recent snapshots resolvable while an already-started paste is
            // still listing or opening them. The list is bounded and cleared at
            // session teardown, so no path survives a disconnect.
            _offers.Add(new Offer(id, sources));
            _latest=id;
            if (_offers.Count > RetainedOffers) _offers.RemoveAt(0);
        }
        return files;
    }

    // Session teardown: drop every snapshot so no path survives a disconnect.
    public void Clear() { lock (_sync) { _latest=null;_offers.Clear();_sent.Clear(); } }

    private Offer Find(string path, bool pin = false)
    {
        lock (_sync)
        {
            var offer = _offers.LastOrDefault(candidate =>
                path.Equals(candidate.Id, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(candidate.Id + "/", StringComparison.OrdinalIgnoreCase));
            if (offer == null)
            {
                _sent.RemoveAll(entry => entry.Expires <= Now);
                foreach (var sent in _sent)
                    if (path == sent.Selection.Id || pin && path.StartsWith(sent.Selection.Id + "/", StringComparison.Ordinal))
                        return sent.Selection;
                throw new IOException("Selection is no longer available");
            }
            return offer;
        }
    }

    private static Source FindSource(Offer offer, string relative)
    {
        int separator = relative.IndexOf('/');
        string name = separator < 0 ? relative : relative[..separator];
        if (!offer.Sources.TryGetValue(name, out var source) || separator >= 0 && !source.Entry.Directory)
            throw new IOException("Path is outside the copied selection");
        return source;
    }

    public TransferEntry[] List(string path, int offset)
    {
        path = TransferPaths.Relative(path);
        var offer = Find(path);
        if (path.Length == offer.Id.Length)
            return offer.Sources.Values.Select(source => source.Entry).Skip(offset).Take(TransferLimits.ListPage).ToArray();
        string relative = path[(offer.Id.Length + 1)..];
        var folder = FindSource(offer, relative);
        return folder.Root.List(relative, offset).Select(entry => entry with { Path = offer.Id + "/" + entry.Path })
            .Where(entry => TransferPaths.Relative(entry.Path) == entry.Path).ToArray();
    }

    internal CopiedTree Pin(string path, CancellationToken ct)
    {
        var offer = Find(path, pin: true);
        if (path.Length <= offer.Id.Length || TransferPaths.Relative(path) != path)
            throw new TransferRejectedException("path-denied");
        var name = path[(offer.Id.Length + 1)..];
        if (!offer.Sources.TryGetValue(name, out var source) || source.Entry.Path != path)
            throw new TransferRejectedException("path-denied");
        return new CopiedTree(source.Root, source.Entry with { Path = name }, source.Stamp, ct);
    }

    public TransferReadFile OpenRead(string path)
    {
        path = TransferPaths.Relative(path);
        var offer = Find(path);
        if (path.Length == offer.Id.Length) throw new IOException("Expected a copied file");
        string relative = path[(offer.Id.Length + 1)..];
        return FindSource(offer, relative).Root.OpenRead(relative);
    }
}
