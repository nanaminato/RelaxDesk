using RelaxDesk.Core.Clipboard;

namespace RelaxDesk.Core.Transfers;

public sealed record ClipboardCheckpoint(string Token, long Offset, string Prefix)
{
    public override string ToString() => $"Clipboard checkpoint at {Offset}";
}

public sealed partial class FileTransferClient
{
    public async Task<TransferEntry[]> PinDownload(TransferEntry selected, string token, CancellationToken ct)
    {
        if (!SupportsClipboardDownload) throw new TransferRejectedException("resume-unavailable");
        var parts = selected.Path.Split('/');
        if (parts.Length != 2 || !ClipboardFiles.IsOfferId(parts[0]) || TransferPaths.Relative(selected.Path) != selected.Path)
            throw new InvalidDataException("Invalid copied root");
        var root = selected with { Path = parts[1] };
        var manifest = new List<TransferEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        await _operation.WaitAsync(ct);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string id = Guid.NewGuid().ToString("N");
                bool first = manifest.Count == 0;
                await Send(new(first ? "download-pin" : "download-page", id,
                    Path: first ? selected.Path : null, Offset: manifest.Count, ResumeToken: token));
                var reply = await Response(id, "entries", timeout: TimeSpan.FromMinutes(2));
                if (reply.Offset != manifest.Count) throw new InvalidDataException("Unexpected manifest offset");
                foreach (var entry in reply.Entries!)
                {
                    int slash = entry.Path.LastIndexOf('/');
                    if (manifest.Count >= TransferPaths.MaximumEntries || TransferPaths.Relative(entry.Path) != entry.Path ||
                        !seen.Add(entry.Path) || entry.Directory && entry.Length != 0 ||
                        (manifest.Count == 0 ? entry != root : slash < 1 || !directories.Contains(entry.Path[..slash])))
                        throw new InvalidDataException("Invalid download manifest");
                    if (entry.Directory) directories.Add(entry.Path);
                    manifest.Add(entry);
                }
                if (reply.Entries.Length < TransferLimits.ListPage) break;
            }
            if (manifest.Count == 0) throw new InvalidDataException("Empty download manifest");
            return manifest.ToArray();
        }
        catch (ChannelInterrupted error) { FailChannel(error); throw; }
        finally { _operation.Release(); }
    }

    public async Task ReleaseDownload(string token, CancellationToken ct)
    {
        if (!SupportsClipboardDownload) return;
        await _operation.WaitAsync(ct);
        try
        {
            string id = Guid.NewGuid().ToString("N");
            await Send(new("download-release", id, ResumeToken: token));
            await Response(id, "result");
        }
        catch (ChannelInterrupted error) { FailChannel(error); throw; }
        finally { _operation.Release(); }
    }
}
