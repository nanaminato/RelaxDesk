using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RelaxDesk.Core.Transfers;

namespace RelaxDesk.Windows.Transfers;

public sealed partial class FileTransferResumeStore
{
    // Journal outside the shared tree. Never accept a path or a file identity from a resume request.
    internal sealed record Checkpoint(string Path, long Length, string Hash, string Proof, Guid Temporary,
        string Stamp, long Offset, string State, DateTimeOffset Updated, string? Destination = null, bool Overwrite = false);

    internal sealed class DurableLease : IDisposable
    {
        readonly string journal;
        readonly FileStream exclusive;
        readonly WindowsFileRoot root;
        readonly string proof;
        public Checkpoint? Record { get; private set; }
        public bool Committed => Record?.State == "committed";

        public DurableLease(WindowsFileRoot root, string owner, TransferMessage request)
        {
            this.root = root;
            string directory = JournalDirectory(root);
            Directory.CreateDirectory(directory);
            journal = Path.Combine(directory, Digest(owner + "/" + request.Id) + ".json");
            proof = Digest(request.ResumeToken!);
            exclusive = LockJournal(journal);
            try
            {
                if (!File.Exists(journal)) return;
                Record = Read(journal);
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(proof), Convert.FromHexString(Record.Proof)))
                    throw new TransferRejectedException("resume-unavailable");
                if (Record.State == "committing" && File.Exists(root.Resolve(Record.Destination ?? Record.Path)))
                {
                    // Crash between rename and the terminal journal update. A matching name alone is insufficient.
                    var final = root.OpenRead(Record.Destination ?? Record.Path);
                    try
                    {
                        var info = WindowsFileRoot.Information(final.Stream.SafeFileHandle);
                        if (WindowsFileRoot.Stamp(info) == Record.Stamp && final.Stream.Length == Record.Length)
                            SetState("committed");
                        else if (!Record.Overwrite && request.Kind != "upload-cancel") throw new TransferRejectedException("exists");
                    }
                    finally { final.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                }
            }
            catch { exclusive.Dispose(); throw; }
        }

        static FileStream LockJournal(string file)
        {
            try { return new(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) { throw new TransferRejectedException("busy"); }
        }
        static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        static string JournalDirectory(WindowsFileRoot root) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelaxDesk", "UploadJournal", Digest(root.Identity));

        static Checkpoint Read(string path) => JsonSerializer.Deserialize<Checkpoint>(File.ReadAllBytes(path))
            ?? throw new InvalidDataException("Invalid upload checkpoint");

        void Save(Checkpoint record)
        {
            using (var stream = new FileStream(journal + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, record);
                stream.Flush(true);
            }
            File.Move(journal + ".tmp", journal, true);
            Record = record;
        }

        public async Task<IncomingTransferFile?> Open(TransferMessage request,
            Func<string, long, bool, Task<(IncomingTransferFile File, string Path)>> create,
            Func<string, CancellationToken, Task<UploadConflictResolution>>? resolve, CancellationToken ct)
        {
            if (Record is { } previous)
            {
                if (previous.State == "cancelled") throw new TransferRejectedException("cancelled");
                if (previous.Hash != request.Hash || previous.Path != request.Path || previous.Length != request.Length)
                    throw new TransferRejectedException("source-changed");
                if (Committed) return null;
                try { return Reopen(root, previous); }
                catch (TransferRejectedException error) when (error.Code == "exists" && previous.Overwrite && resolve != null)
                {
                    // Overwrite consent belongs to the current operation. A reconnect must ask again.
                    var target = previous.Destination ?? previous.Path;
                    if (await resolve(target, ct) != UploadConflictResolution.Overwrite) throw;
                    return root.ReopenUpload(target, previous.Length, previous.Temporary, previous.Stamp, previous.Offset, overwrite: true);
                }
            }
            Prune(root, request.Length);
            var (file, targetPath) = await create(request.Path!, request.Length, false);
            try
            {
                file.Persist();
                Save(new(request.Path!, request.Length, request.Hash!, proof, file.TemporaryId, file.Stamp,
                    0, "open", DateTimeOffset.UtcNow, targetPath, file.Overwrite));
                return file;
            }
            catch { await file.DisposeAsync(); throw; }
        }

        static IncomingTransferFile Reopen(WindowsFileRoot root, Checkpoint record, bool deleting = false) =>
            root.ReopenUpload(record.Destination ?? record.Path, record.Length, record.Temporary, record.Stamp, record.Offset, deleting);

        public void Confirm(IncomingTransferFile file, string state = "open")
        {
            file.Persist();
            Save(Record! with { Offset = file.ReceivedBytes, State = state, Updated = DateTimeOffset.UtcNow });
        }

        public void SetState(string state) => Save(Record! with { State = state, Updated = DateTimeOffset.UtcNow });

        public async Task Cancel()
        {
            if (Committed || Record?.State == "cancelled") return;
            if (Record is null)
            {
                Save(new("", 0, "", proof, Guid.Empty, "", 0, "cancelled", DateTimeOffset.UtcNow));
                return;
            }
            await using var partial = Reopen(root, Record, deleting: true);
            SetState("cancelled");
        }

        public static void Prune(WindowsFileRoot root, long requested)
        {
            string dir = JournalDirectory(root);
            if (!Directory.Exists(dir)) return;
            int active = 0;
            long bytes = 0;
            foreach (string path in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    var record = Read(path);
                    if (record.Updated + TimeSpan.FromDays(7) < DateTimeOffset.UtcNow)
                    {
                        using var held = LockJournal(path);
                        if (Read(path) != record) continue;
                        if (record.State is "open" or "committing")
                        {
                            var file = Reopen(root, record, deleting: true);
                            file.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        }
                        File.Delete(path);
                        continue;
                    }
                    if (record.State is "open" or "committing") { active++; bytes += record.Length; }
                }
                catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
            }
            if (active >= 64 || requested > MaximumRetainedBytes - bytes) throw new TransferRejectedException("busy");
        }

        public void Dispose() => exclusive.Dispose();
    }

    // Opaque root identity survives process restart and changes if the selected directory is replaced.
    public string DurableScope => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_root.Identity)))[..32];

    internal DurableLease OpenDurable(string owner, TransferMessage request)
    {
        if (string.IsNullOrEmpty(owner) || !_root.SameIdentity()) throw new TransferRejectedException("access-denied");
        return new(_root, owner, request);
    }
}
