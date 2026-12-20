using System.Security.Cryptography;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

// Legacy v2 entries are process-local. Authorization is checked by the current data worker before
// every lookup; a ticket never grants a new session access to this directory.
public sealed partial class FileTransferResumeStore : IAsyncDisposable
{
    public const int MaximumEntries = 8;
    public const long MaximumRetainedBytes = 64L * 1024 * 1024 * 1024;
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);
    private readonly string _directory;
    private readonly object _sync = new();
    private readonly List<Entry> _entries = [];
    private readonly TimeProvider _clock;
    private readonly Action<string>? _diagnostic;
    public int CleanupFailures { get; private set; }
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _cleanup;
    private bool _disposed;
    private string _scope = Guid.NewGuid().ToString("N");
    private WindowsFileRoot _root;
    internal sealed class Entry
    {
        public required string Path;
        public string? Owner { get; init; }
        public bool Download, Overwrite, Active = true, Committed;
        public long Length, SentBytes;
        public string Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), FinalHash = "";
        public DateTimeOffset Expires;
        public IncomingTransferFile? Upload;
        public TransferReadFile? Source;
        public IncrementalHash? CurrentHash, PreviousHash;
        public long CurrentOffset, PreviousOffset;
        public override string ToString() => "Resume entry [paths/tickets redacted]";
    }
    readonly string? _browseScope;
    public bool AllowsBrowsing(WindowsFileRoot? root) =>
        root != null && _browseScope == root.Scope && _root.Identity == root.Identity && root.SameIdentity();

    public FileTransferResumeStore(string directory, TimeProvider? clock = null, Action<string>? diagnostic = null, string? browseScope = null)
    {
        _directory = Path.GetFullPath(directory); _root = new(_directory); _clock = clock ?? TimeProvider.System; _diagnostic = diagnostic;
        if (browseScope == _root.Scope) _browseScope = browseScope;
        _cleanup = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            try { while (await timer.WaitForNextTickAsync(_stop.Token)) await Prune(); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        });
    }
    public async Task<string> Scope()
    {
        if (!_root.SameIdentity()) { await Clear(); _root = new(_directory); }
        await Prune(); lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); return _scope; }
    }
    internal async Task<Entry> Begin(string path, long length, bool overwrite, bool download, string? owner = null)
    {
        await Prune(); path = TransferPaths.Relative(path);
        var entry = new Entry { Path = path, Length = length, Overwrite = overwrite, Download = download, Owner = owner };
        lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); if (_entries.Count >= MaximumEntries) throw new TransferRejectedException("busy"); _entries.Add(entry); }
        try
        {
            if (download) { entry.Source = _root.OpenRead(path); entry.Length = entry.Source.Stream.Length; }
            else entry.Upload = _root.CreateUpload(path, length, overwrite);
            return entry;
        }
        catch { await Remove(entry); throw; }
    }
    internal async Task<Entry> Resume(string token, string path, long length, bool overwrite, bool download, string? owner = null)
    {
        await Prune(); path = TransferPaths.Relative(path); Entry? found;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            found = _entries.FirstOrDefault(entry => CryptographicOperations.FixedTimeEquals(Convert.FromHexString(entry.Token), Convert.FromHexString(token)));
            if (found is null || found.Active || found.Owner != owner || found.Download != download ||
                !found.Path.Equals(path, StringComparison.Ordinal) || !download && (found.Length != length || found.Overwrite != overwrite))
                throw new TransferRejectedException("resume-unavailable");
            found.Active = true; found.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        }
        return found;
    }
    internal async Task Suspend(Entry entry, bool allowed)
    {
        bool keep;
        lock (_sync)
        {
            keep = allowed && !_disposed && _entries.Contains(entry);
            entry.Active = false; entry.Expires = _clock.GetUtcNow() + Retention;
            if (_entries.Sum(item => item.Upload?.ReceivedBytes ?? 0) > MaximumRetainedBytes) keep = false;
        }
        if (!keep) await Remove(entry);
    }
    internal async Task Remove(Entry entry)
    {
        lock (_sync) _entries.Remove(entry);
        await Release(entry);
    }
    internal async Task Forget(string token, string? owner)
    {
        Entry? entry; lock (_sync)
        {
            entry = _entries.FirstOrDefault(item => !item.Active && item.Owner == owner &&
                CryptographicOperations.FixedTimeEquals(Convert.FromHexString(item.Token), Convert.FromHexString(token)));
            if (entry is null) throw new TransferRejectedException("resume-unavailable"); _entries.Remove(entry);
        }
        await Release(entry);
    }

    private async Task Release(Entry entry)
    {
        void Failed(Exception error) { CleanupFailures++; _diagnostic?.Invoke($"file_resume_cleanup_failed error_type={error.GetType().Name} hresult=0x{error.HResult:X8}"); }
        if (entry.Upload is { } upload) { entry.Upload = null; try { await upload.DisposeAsync(); } catch (Exception error) { Failed(error); } }
        if (entry.Source is { } source) { entry.Source = null; try { await source.DisposeAsync(); } catch (Exception error) { Failed(error); } }
        entry.CurrentHash?.Dispose(); entry.PreviousHash?.Dispose(); entry.CurrentHash = entry.PreviousHash = null;
    }
    public async Task Clear()
    {
        Entry[] abandoned;
        lock (_sync)
        {
            // The Host joins its file worker before clearing/rebinding scope.
            if (_entries.Any(entry => entry.Active)) throw new InvalidOperationException("Cannot clear an active file worker");
            _pins.Clear();
            abandoned = _entries.ToArray(); _entries.Clear(); _scope = Guid.NewGuid().ToString("N");
        }
        foreach (var entry in abandoned) await Release(entry);
    }

    private async Task Prune()
    {
        Entry[] expired;
        lock (_sync)
        {
            PrunePins();
            expired = _entries.Where(entry => !entry.Active && entry.Expires <= _clock.GetUtcNow()).ToArray();
            foreach (var entry in expired) _entries.Remove(entry);
        }
        foreach (var entry in expired) await Release(entry);
    }
    public async ValueTask DisposeAsync()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; }
        _stop.Cancel(); await _cleanup; await Clear(); _stop.Dispose();
    }
}
