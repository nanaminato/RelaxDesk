using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Windows.Clipboard;

namespace RelaxDesk.Windows.Transfers;

// Confirmed file clipboard copy uses the ordinary scoped transfer queue. A
// CF_HDROP publication occurs only after every job commits; no app paste/drag
// injection and no virtual OLE file object is involved.
public sealed class FileClipboardTransfer(FileTransferClient client,FileTransferQueue queue,ILocalFileClipboard local,Func<bool> allowed,Func<int>? maxClipboardFiles=null)
{
    private StagedFiles? _uploaded;
    private string[]? _downloaded;
    private WindowsFileRoot? _downloadRoot;
    public bool CanPrepareRemote=>_uploaded is not null;
    public bool CanPrepareLocal=>_downloaded is not null;
    private int MaxClipboardFiles()=>maxClipboardFiles is null?ClipboardFiles.MaximumEntries:Math.Clamp(maxClipboardFiles(),1,ClipboardFiles.MaximumEntries);
    private void Check(CancellationToken ct){ct.ThrowIfCancellationRequested();if(!allowed()||!queue.Enabled||!client.Active)throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text260"));}
    private static string Stage()=>"RelaxDesk-Clipboard-"+Guid.NewGuid().ToString("N");

    private async Task<TransferJobSnapshot[]> Complete(Guid[] ids,CancellationToken ct)
    {
        var selected=ids.ToHashSet();
        try
        {
            while(true)
            {
                Check(ct);var jobs=queue.Snapshot().Where(job=>selected.Contains(job.Id)).ToArray();
                if(jobs.Length!=ids.Length)throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text087"));
                var rejected = jobs.FirstOrDefault(job => job.RejectionCode is not null);
                if (rejected?.RejectionCode is { } code) throw new TransferRejectedException(code);
                if(jobs.Any(job=>job.State is TransferJobState.Failed or TransferJobState.Cancelled or TransferJobState.Skipped or TransferJobState.Interrupted or TransferJobState.Retried))throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text270"));
                if(jobs.All(job=>job.State==TransferJobState.Completed))return jobs;
                await Task.Delay(50,ct);
            }
        }
        catch{foreach(Guid id in ids)queue.Cancel(id);throw;}
    }
    public async Task Upload(LocalClipboardFiles selection,CancellationToken ct)
    {
        Check(ct);int maxEntries=MaxClipboardFiles();_=ClipboardFileFormat.Encode(selection.Paths,maxEntries);
        var fresh=await local.ReadFiles(ct);if(fresh is null||fresh.Version!=selection.Version||!fresh.Paths.SequenceEqual(selection.Paths,StringComparer.OrdinalIgnoreCase))throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text331"));
        _uploaded = await StageUpload(client, queue, selection.Paths, maxEntries, ct, () => Check(ct),
            ids => Complete(ids, ct));
        if(await local.ClipboardVersion(ct)!=selection.Version)throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text330"));
        Check(ct);
        await client.PrepareClipboard(_uploaded.Files, _uploaded.Version, ct);
    }

    internal sealed record StagedFiles(ClipboardFiles Files, long Version);

    internal static async Task<StagedFiles> StageUpload(FileTransferClient client, FileTransferQueue queue,
        string[] paths, int maxEntries, CancellationToken ct, Action check, Func<Guid[], Task<TransferJobSnapshot[]>> complete)
    {
        var version = await client.ClipboardVersion(ct);
        check();
        string stage = Stage();
        await client.CreateDirectory(stage, ct);
        var jobs = await queue.EnqueueUploads(paths, stage, ct, maxEntries);
        var completed = await complete(jobs);
        check();
        var tops = paths.Select(path => stage + "/" + Path.GetFileName(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new ClipboardFiles(completed.Where(job => tops.Contains(job.RemotePath)).Select(job => job.RemotePath).ToArray());
        if (!ClipboardFiles.Valid(files, maxEntries) || files.Paths.Length != paths.Length)
            throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text274"));
        return new(files, version);
    }

    private async Task<TransferEntry> Describe(string path,CancellationToken ct)
    {
        int separator=path.LastIndexOf('/');string directory=separator<0?"":path[..separator];
        for(int offset=0;offset<=TransferPaths.MaximumEntries;offset+=TransferLimits.ListPage)
        {
            Check(ct);var entries=await client.List(directory,offset,ct);var found=entries.FirstOrDefault(entry=>entry.Path==path);if(found is not null)return found;if(entries.Length<TransferLimits.ListPage)break;
        }
        throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text168"));
    }
    public async Task Download(ClipboardFiles offer,string destination,CancellationToken ct,long? expectedVersion=null)
    {
        Check(ct);if(!ClipboardFiles.Valid(offer,MaxClipboardFiles()))throw new InvalidDataException("Invalid clipboard file offer");
        long prior=expectedVersion??await local.ClipboardVersion(ct);
        if(expectedVersion is not null&&await local.ClipboardVersion(ct)!=prior)throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text330"));
        var entries=new List<TransferEntry>();foreach(string path in offer.Paths)entries.Add(await Describe(path,ct));
        string stage=Stage();var root=await Task.Run(()=>{var selected=new WindowsFileRoot(destination);selected.CreateDirectory(stage);return new WindowsFileRoot(Path.Combine(destination,stage));},ct);
        string folder=Path.Combine(destination,stage);Guid[] jobs=await queue.EnqueueDownloads(entries.ToArray(),folder,ct,MaxClipboardFiles());var completed=await Complete(jobs,ct);Check(ct);
        _downloaded=completed.Where(job=>offer.Paths.Contains(job.RemotePath,StringComparer.OrdinalIgnoreCase)).Select(job=>Path.Combine(folder,job.LocalRelativePath!.Replace('/',Path.DirectorySeparatorChar))).ToArray();_downloadRoot=root;
        if(_downloaded.Length!=offer.Paths.Length)throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text075"));
        _=root.DescribeClipboard(_downloaded);if(!await local.PublishFiles(_downloaded,prior,ct))throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text332"));
    }
    public async Task PrepareRemote(CancellationToken ct)
    {Check(ct);if(_uploaded is null)throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text183"));long version=await client.ClipboardVersion(ct);Check(ct);await client.PrepareClipboard(_uploaded.Files,version,ct);}
    public async Task PrepareLocal(CancellationToken ct)
    {
        Check(ct);if(_downloaded is null||_downloadRoot is null)throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text184"));_=_downloadRoot.DescribeClipboard(_downloaded);
        long prior=await local.ClipboardVersion(ct);Check(ct);if(!await local.PublishFiles(_downloaded,prior,ct))throw new IOException(Strings.Get("Ui.FileClipboardTransfer.Text135"));
    }
}
