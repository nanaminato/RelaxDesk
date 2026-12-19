using RelaxDesk.Core.Clipboard;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Windows.Clipboard;

public interface ILocalFileClipboard
{
    Task<long> ClipboardVersion(CancellationToken ct);
    Task<LocalClipboardFiles?> ReadFiles(CancellationToken ct);
    Task<bool> PublishFiles(string[] paths,long expectedVersion,CancellationToken ct);
}
public interface IFileClipboardPublisher
{
    Task<long> ClipboardVersion(CancellationToken ct);
    Task<bool> PrepareFiles(ClipboardFiles files,long expectedVersion,CancellationToken ct);
}
public sealed partial class WindowsTextClipboard:ILocalFileClipboard,IFileClipboardPublisher
{
    private readonly WindowsFileRoot? _clipboardFileRoot;
    private readonly Action<ClipboardFiles?>? _fileOffer;
    private readonly ClipboardFileSources? _fileSources;
    private readonly Action<LocalClipboardFiles>? _localFilesChanged;
    private readonly Action<ClipboardFiles, long>? _remoteFilesReceived;
    private readonly Func<int>? _maxClipboardFiles;
    private readonly Action<int, int>? _clipboardFileLimitExceeded;
    private long _observedClipboardVersion, _publishedFileVersion, _lastLimitNotifiedSequence;
    private string? _lastLimitNotifiedOffer;

    private int MaxClipboardFiles() => _maxClipboardFiles is null ? ClipboardFiles.MaximumEntries : Math.Clamp(_maxClipboardFiles(), 1, ClipboardFiles.MaximumEntries);
    private readonly object _fileCommandSync=new();
    private Action<ClipboardFormats>? _fileCommand;
    private Action? _cancelFileCommand;

    private async Task<T> ScheduleFileCommand<T>(Func<ClipboardFormats,T> operation,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();var done=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action cancel=()=>done.TrySetCanceled();
        lock(_fileCommandSync)
        {
            if(_window==0)throw new ObjectDisposedException(nameof(WindowsTextClipboard));
            if(_fileCommand is not null)throw new IOException("Another clipboard file operation is pending");
            _fileCommand=formats=>
            {
                if(ct.IsCancellationRequested){done.TrySetCanceled(ct);return;}
                try{if(!formats.Files)throw new IOException("Clipboard file permission is off");done.TrySetResult(operation(formats));}catch(Exception error){done.TrySetException(error);}
            };
            _cancelFileCommand=cancel;
        }
        using var registration=ct.Register(()=>
        {
            lock(_fileCommandSync)
            {
                if(!ReferenceEquals(_cancelFileCommand,cancel))return;
                _fileCommand=null;
                _cancelFileCommand=null;
            }
            done.TrySetCanceled(ct);
        });
        return await done.Task.WaitAsync(ct);
    }

    private void RunFileCommand(ClipboardFormats formats)
    {
        Action<ClipboardFormats>? command;lock(_fileCommandSync){command=_fileCommand;_fileCommand=null;_cancelFileCommand=null;}command?.Invoke(formats);
    }

    private void CancelFileCommand(){lock(_fileCommandSync){_fileCommand=null;_cancelFileCommand?.Invoke();_cancelFileCommand=null;}}
    // Explorer, the RDP clipboard service or a clipboard manager can hold the
    // clipboard for a few milliseconds. File commands are interactive, so retry
    // briefly instead of failing a whole copy/paste.
    private bool TryOpenClipboard()
    {
        for(int attempt=0;attempt<10;attempt++)
        {
            if(OpenClipboard(_window))return true;
            Thread.Sleep(10);
        }
        return false;
    }

    private void ClearPublishedFiles()
    {
        if(_publishedFileVersion==0&&_publishedFileMarker is null)return;
        if(!TryOpenClipboard())return;
        try
        {
            // Only a CF_HDROP this adapter published is cleared. Text, HTML or
            // image content that replaced it must remain on the clipboard.
            bool ours=IsClipboardFormatAvailable(15)&&
                (GetClipboardSequenceNumber()==_publishedFileVersion||
                 _publishedFileMarker is not null&&ReadMarker()==_publishedFileMarker);
            if(ours)EmptyClipboard();
            _publishedFileVersion=0;_publishedFileMarker=null;
        }
        finally{CloseClipboard();}
    }

    private ClipboardContentSnapshot ReadFileBaseline(ClipboardFormats formats)
    {
        if(!ReadContent(formats,out var snapshot))throw new IOException("Clipboard is busy; copy again and retry");
        return snapshot;
    }

    public Task<long> ClipboardVersion(CancellationToken ct)=>ScheduleFileCommand(formats=>
    {
        ReadFileBaseline(formats);
        return _fileClipboardVersion;
    },ct);
    public bool UsesVirtualFiles => _remoteFilePull is not null;

    public Task<(ClipboardFiles Files, long Version)?> ReadVirtualFileSelection(CancellationToken ct)
        => ScheduleFileCommand<(ClipboardFiles, long)?>(formats =>
        {
            var snapshot = ReadFileBaseline(formats);
            return _virtualFiles is { Current: true } selection && GetClipboardSequenceNumber() == snapshot.Version
                ? (selection.CopySelection(), _fileClipboardVersion)
                : null;
        }, ct);

    public Task<bool> PrepareVirtualFiles(ClipboardFiles files, long expectedVersion, CancellationToken ct)
        => ScheduleFileCommand(formats =>
        {
            int max = MaxClipboardFiles();
            if (files.Paths.Length > max)
            {
                string? offerKey = files.Paths.Length > 0 ? files.Paths[0].Split('/')[0] : null;
                if (offerKey is null || !string.Equals(_lastLimitNotifiedOffer, offerKey, StringComparison.Ordinal))
                {
                    _lastLimitNotifiedOffer = offerKey;
                    _clipboardFileLimitExceeded?.Invoke(files.Paths.Length, max);
                }
                return false;
            }
            if (!ClipboardFiles.Valid(files, max)) return false;
            var snapshot = ReadFileBaseline(formats);
            return _remoteFilePull is not null && expectedVersion == _fileClipboardVersion &&
                PublishVirtualFiles(files, snapshot.Version, out _);
        }, ct);

    public Task<bool> PrepareFiles(ClipboardFiles files,long expectedVersion,CancellationToken ct)
    {
        if(_clipboardFileRoot is null||!ClipboardFiles.Valid(files))throw new InvalidDataException("Clipboard file scope unavailable");
        var owned=files.Own();
        return ScheduleFileCommand(formats=>
        {
            var snapshot=ReadFileBaseline(formats);
            return (expectedVersion==_fileClipboardVersion||expectedVersion==snapshot.Version)&&
                TryWrite(new ClipboardContent(Files:owned),snapshot.Version,out _);
        },ct);
    }
    public Task<LocalClipboardFiles?> ReadFiles(CancellationToken ct)=>ScheduleFileCommand<LocalClipboardFiles?>(formats=>
    {
        ReadFileBaseline(formats);
        return new(_fileClipboardVersion,_observedFilePaths?.ToArray()??[]);
    },ct);
    public Task<bool> PublishFiles(string[] paths,long expectedVersion,CancellationToken ct)
    {
        byte[] bytes=ClipboardFileFormat.Encode(paths,MaxClipboardFiles());
        string marker="publish:"+Guid.NewGuid().ToString("N");
        return ScheduleFileCommand(formats=>
        {
            var snapshot=ReadFileBaseline(formats);
            if(expectedVersion!=_fileClipboardVersion&&expectedVersion!=snapshot.Version)return false;
            nint drop=0,tag=0;
            try
            {
                drop=Allocate(bytes);tag=Allocate(StrictUtf8.GetBytes(marker+"\0"));
                if(!TryOpenClipboard())return false;
                try
                {
                    if(GetClipboardSequenceNumber()!=snapshot.Version||!EmptyClipboard())return false;
                    if(SetClipboardData(15,drop)==0){EmptyClipboard();return false;}
                    drop=0;
                    if(SetClipboardData(Format(ref _markerFormat,"RelaxDesk.ClipboardSnapshot"),tag)==0){EmptyClipboard();return false;}
                    tag=0;
                }
                finally{CloseClipboard();}
                // Final sequence only exists after CloseClipboard.
                _publishedFileVersion=GetClipboardSequenceNumber();
                _publishedMarker=marker;
                _publishedFileMarker=marker;
                _publishedText=false;_publishedHtml=false;_publishedPng=false;
                _publishedTextDigest="";_publishedHtmlDigest="";
                _publishedFilePaths=paths.ToArray();
                _cached=null;_richCached=null;return true;
            }
            finally{if(drop!=0)GlobalFree(drop);if(tag!=0)GlobalFree(tag);}
        },ct);
    }
}
