using System.Runtime.InteropServices;
using System.Text;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Clipboard;

// Shares the text adapter's HWND, thread affinity and process-wide blocked-call
// lease. Session integration must select one synchronizer, never two workers.
public sealed partial class WindowsTextClipboard:IContentClipboard
{
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);

    private readonly ClipboardFilePull? _remoteFilePull;
    private VirtualFileClipboard? _virtualFiles;
    private uint _pngFormat,_mimePngFormat,_htmlFormat,_markerFormat,_shellIdListFormat;

    private void ClearVirtualFiles()
    {
        var previous = _virtualFiles;
        _virtualFiles = null;
        previous?.Invalidate();
    }

    private bool PublishVirtualFiles(ClipboardFiles files, long expectedVersion, out long writtenVersion)
    {
        writtenVersion = expectedVersion;
        if (!ClipboardFilePull.ValidOffer(files)) throw new InvalidDataException("Invalid remote file selection");
        if (GetClipboardSequenceNumber() != expectedVersion) return false;
        var next = new VirtualFileClipboard(_remoteFilePull!, files);
        next.Publish();
        ClearVirtualFiles();
        _virtualFiles = next;
        writtenVersion = GetClipboardSequenceNumber();
        _observedFilePaths = null;
        _fileSources?.ClearLatest();
        TrackClipboard(writtenVersion, null);
        _cached = null;
        _richCached = null;
        return true;
    }

    private ClipboardContentSnapshot? _richCached;
    private ClipboardFormats _cachedFormats;
    private string? _publishedMarker;
    private string? _publishedFileMarker;
    private bool _publishedText,_publishedHtml,_publishedPng;
    private bool _hasObservedClipboard;
    private string _publishedTextDigest="",_publishedHtmlDigest="",_publishedPngDigest="";
    private string? _observedIdentity;
    private long _fileClipboardVersion;
    private string[]? _observedFilePaths;
    private string[] _publishedFilePaths=[];
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static string TextDigest(string value)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(StrictUtf8.GetBytes(value)));
    private uint Format(ref uint value,string name){if(value==0)value=RegisterClipboardFormat(name);if(value==0)throw new IOException("Clipboard format registration unavailable");return value;}

    private static bool ReadMemory(uint format,int maximum,out byte[]? bytes)
    {
        bytes=null;if(!IsClipboardFormatAvailable(format))return true;
        nint memory=GetClipboardData(format);if(memory==0)return false;nuint length=GlobalSize(memory);if(length==0||length>(nuint)maximum)return true;
        nint pointer=GlobalLock(memory);if(pointer==0)return false;
        try{bytes=new byte[(int)length];Marshal.Copy(pointer,bytes,0,bytes.Length);return true;}finally{GlobalUnlock(memory);}
    }
    // Marker format is local only and never travels over the session. It lets a
    // reader prove that the current clipboard state came from this adapter.
    private string? ReadMarker()
    {
        if(!ReadMemory(Format(ref _markerFormat,"RelaxDesk.ClipboardSnapshot"),256,out var raw)||raw is null)return null;
        int end=Array.IndexOf(raw,(byte)0);if(end>=0)raw=raw[..end];
        try{return StrictUtf8.GetString(raw);}catch(DecoderFallbackException){return null;}
    }

    private static byte[] NormalizePng(byte[] png)
    {
        var pixels = ClipboardImageCodec.DecodePng(png, out int width, out int height);
        return ClipboardImageCodec.Encode(pixels, width, height);
    }

    private static byte[] ReadPngAllocation(byte[] allocated)
    {
        // GlobalSize describes the allocation, not the length of a clipboard PNG.
        // Never decode or transmit unused space following the validated IEND.
        int offset = 8;
        while (offset <= allocated.Length - 12)
        {
            uint length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(allocated.AsSpan(offset));
            if (length > allocated.Length - offset - 12) break;
            int next = offset + (int)length + 12;
            if (allocated.AsSpan(offset + 4, 4).SequenceEqual("IEND"u8))
                return NormalizePng(next == allocated.Length ? allocated : allocated[..next]);
            offset = next;
        }
        throw new InvalidDataException("Invalid PNG clipboard allocation");
    }

    private bool TryReadImage(out byte[]? png)
    {
        png = null;
        bool busy = false;
        uint standard = Format(ref _pngFormat, "PNG");
        uint mime = Format(ref _mimePngFormat, "image/png");
        ReadOnlySpan<uint> formats = [standard, mime, DibV5, 8];
        foreach (uint format in formats)
        {
            bool encoded = format == standard || format == mime;
            int maximum = encoded ? ClipboardContentRules.MaximumPngBytes + 64 : ClipboardContentRules.MaximumPixels * 4 + 8192;
            // Windows advertises synthesized bitmap formats even when conversion
            // fails. A different representation of the same copy may still work.
            if (!ReadMemory(format, maximum, out var raw))
            {
                busy = true;
                continue;
            }
            if (raw is null) continue;
            try
            {
                png = encoded ? ReadPngAllocation(raw) : ClipboardImageCodec.DibToPng(raw);
                return true;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or OverflowException) { }
        }
        return !busy;
    }

    private void TrackClipboard(long sequence,string? identity)
    {
        // Keep the original sequence as an opaque file-publication token
        // while the visible content remains equivalent.
        if(_observedClipboardVersion!=sequence&&(identity is null||identity!=_observedIdentity))
            _fileClipboardVersion=sequence;
        _observedClipboardVersion=sequence;
        _observedIdentity=identity;
        _hasObservedClipboard = true;
    }

    private static bool IsStagedFile(string path)
    {
        string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"RelaxDesk");
        foreach(string name in new[]{"Clipboard","Transfers"})
        {
            string prefix=Path.Combine(root,name)+Path.DirectorySeparatorChar;
            if(!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
            string relative=path[prefix.Length..];
            int separator=relative.IndexOf(Path.DirectorySeparatorChar);
            string folder=separator<0?relative:relative[..separator];
            if(folder.StartsWith("RelaxDesk-Clipboard-",StringComparison.OrdinalIgnoreCase))return true;
        }
        return false;
    }
    public bool TryRead(ClipboardFormats formats,out ClipboardContentSnapshot snapshot)
    {
        Verify();RunFileCommand(formats);
        return ReadContent(formats,out snapshot);
    }

    private bool ReadContent(ClipboardFormats formats,out ClipboardContentSnapshot snapshot)
    {
        snapshot=new(0,null);if(!formats.Any)return true;
        PumpMessages();
        Desktop.EnsureInteractiveDesktop();
        return ReadDesktopContent(formats, out snapshot);
    }

    private bool ReadDesktopContent(ClipboardFormats formats, out ClipboardContentSnapshot snapshot)
    {
        snapshot = new(0, null);
        // Sequence zero can mean an untouched clipboard or denied access.
        // Establish the baseline only after OpenClipboard succeeds.
        uint sequence = GetClipboardSequenceNumber();
        if (_virtualFiles is not null)
        {
            if (formats.Files && _virtualFiles.Current)
            {
                TrackClipboard(sequence, "virtual-files");
                snapshot = new(sequence, null, Echo: true);
                return true;
            }
            ClearVirtualFiles();
            sequence = GetClipboardSequenceNumber();
        }
        if (_delayedImage is not null)
        {
            // Polling our own delayed formats would turn the notification into
            // a network transfer before any application requested the image.
            if (GetClipboardOwner() == _window)
            {
                TrackClipboard(sequence, "delayed-image");
                snapshot = new(sequence, null, Echo: true);
                return true;
            }
            ForgetDelayedImage();
        }
        if(sequence!=0&&_richCached?.Version==sequence&&_cachedFormats==formats){snapshot=_richCached;return true;}
        if(!TryOpenClipboard())return false;
        try
        {
            string? text=null,html=null;byte[]? png=null;
            if(CountClipboardFormats()==0)
            {
                _fileSources?.ClearLatest();
                sequence=GetClipboardSequenceNumber();_publishedMarker=null;_publishedFilePaths=[];_observedFilePaths=null;TrackClipboard(sequence,"clear");
                snapshot=_richCached=new(sequence,new(Clear:true));_cachedFormats=formats;return true;
            }
            string? marker=ReadMarker();bool ownMarker=marker is not null&&marker==_publishedMarker;
            // Screenshot utilities can include a temporary file alongside the
            // actual pixels. Keep Explorer's shell selections on the file path.
            bool files = formats.Files && IsClipboardFormatAvailable(15);
            bool shellSelection = files && IsClipboardFormatAvailable(Format(ref _shellIdListFormat, "Shell IDList Array"));
            if (formats.Image && !shellSelection && !TryReadImage(out png)) return false;
            if(files && png is null)
            {
                if(!ReadMemory(15,ClipboardFileFormat.MaximumBytes,out var drop))return false;
                sequence=GetClipboardSequenceNumber();
                string[]? paths=null;
                if(drop is not null)
                {
                    int max=MaxClipboardFiles();
                    try{paths=ClipboardFileFormat.Decode(drop,max);}
                    catch(InvalidDataException)
                    {
                        if(_hasObservedClipboard&&sequence!=_lastLimitNotifiedSequence&&
                           ClipboardFileFormat.TryCountEntries(drop,out int total)&&total>max)
                        {
                            _lastLimitNotifiedSequence=sequence;
                            _clipboardFileLimitExceeded?.Invoke(total,max);
                        }
                    }
                    catch(Exception error)when(error is IOException or ArgumentException){}
                }
                bool samePaths=paths is not null&&_observedFilePaths is not null&&paths.SequenceEqual(_observedFilePaths,StringComparer.OrdinalIgnoreCase);
                bool echo=paths is not null&&(paths.SequenceEqual(_publishedFilePaths,StringComparer.OrdinalIgnoreCase)||paths.Any(IsStagedFile));
                bool localFileSelection=false;
                ClipboardContent? offered=null;
                if(!echo&&paths is not null)
                {
                    if(samePaths&&_cachedFormats.Files)offered=_richCached?.Content;
                    else try
                    {
                        localFileSelection=_localFilesChanged is not null&&_hasObservedClipboard;
                        if(_fileSources is not null)
                        {
                            if(_hasObservedClipboard)offered=new(Files:_fileSources.Describe(paths));
                        }
                        else if(_clipboardFileRoot is not null)offered=new(Files:_clipboardFileRoot.DescribeClipboard(paths));
                    }
                    catch(Exception error)when(error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException){}
                }
                if(!echo)_publishedFilePaths=[];
                if(offered is null)_fileSources?.ClearLatest();
                _observedFilePaths=paths;
                TrackClipboard(sequence,paths is null?null:"files:"+System.Text.Json.JsonSerializer.Serialize(paths.Select(path=>path.ToUpperInvariant())));
                snapshot=_richCached=new(sequence,offered,localFileSelection,echo);_cachedFormats=formats;
                if(localFileSelection)_localFilesChanged!(new(_fileClipboardVersion,paths!));
                return true;
            }
            if(formats.Text)
            {
                if(!ReadMemory(UnicodeText,ClipboardTextProtocol.MaximumBytes+66,out var raw) && png is null)return false;
                if(raw is not null&&raw.Length%2==0)
                {
                    var chars=MemoryMarshal.Cast<byte,char>(raw);int end=chars.IndexOf('\0');
                    if(end>=0){string value=new(chars[..end]);if(ClipboardTextProtocol.ValidText(value))text=value;}
                }
            }
            if(formats.Html)
            {
                if(!ReadMemory(Format(ref _htmlFormat,"HTML Format"),HtmlClipboardFormat.MaximumBytes,out var raw) && png is null)return false;
                if(raw is not null)HtmlClipboardFormat.TryRead(raw,out html);
            }
            _fileSources?.ClearLatest();
            var content=new ClipboardContent(text,png,html);bool valid=ClipboardContentRules.Valid(content);
            // Compare canonical PNG bytes to handle clipboard managers that
            // republish the pixels without the private format.
            bool partsMatch=(text is not null)==_publishedText&&(html is not null)==_publishedHtml&&(png is not null)==_publishedPng;
            bool textEcho=valid&&_publishedMarker is not null&&partsMatch&&
                (text is null||TextDigest(text)==_publishedTextDigest)&&(html is null||TextDigest(html)==_publishedHtmlDigest)&&
                (png is null||ownMarker||Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png))==_publishedPngDigest);
            if(!textEcho){_publishedMarker=null;_publishedFilePaths=[];}
            _observedFilePaths=null;
            TrackClipboard(GetClipboardSequenceNumber(),valid?ClipboardContentRules.Digest(content):null);
            if (png is not null && !textEcho && _pullImage is not null)
                _imageSource = (_observedClipboardVersion, GetClipboardOwner());
            snapshot=_richCached=new(_observedClipboardVersion,valid?content:null,false,textEcho);_cachedFormats=formats;return true;
        }
        finally{CloseClipboard();}
    }

    private static nint Allocate(byte[] bytes)
    {
        nint memory=GlobalAlloc(0x42,(nuint)bytes.Length);if(memory==0)throw new IOException("Clipboard allocation unavailable");
        nint pointer=GlobalLock(memory);if(pointer==0){GlobalFree(memory);throw new IOException("Clipboard memory lock unavailable");}
        bool copied=false;try{Marshal.Copy(bytes,0,pointer,bytes.Length);copied=true;return memory;}finally{GlobalUnlock(memory);if(!copied)GlobalFree(memory);}
    }
    public bool TryWrite(ClipboardContent content,long expectedVersion,out long writtenVersion)
        => TryWrite(content,expectedVersion,out writtenVersion,null);
    public bool TryWrite(ClipboardContent content,long expectedVersion,out long writtenVersion,string? snapshot)
    {
        Verify();Desktop.EnsureInteractiveDesktop();writtenVersion=expectedVersion;
        if(!ClipboardContentRules.Valid(content))throw new InvalidDataException("Invalid clipboard content");
        if (content.Files is not null && _remoteFilePull is not null)
        {
            int max = MaxClipboardFiles();
            if (content.Files.Paths.Length > max)
            {
                _clipboardFileLimitExceeded?.Invoke(content.Files.Paths.Length, max);
                return false;
            }
            if (!ClipboardFiles.Valid(content.Files, max)) return false;
            return PublishVirtualFiles(content.Files, expectedVersion, out writtenVersion);
        }
        if(content.Files is not null&&_clipboardFileRoot is null)
        {
            int max = MaxClipboardFiles();
            if (content.Files.Paths.Length > max)
            {
                _clipboardFileLimitExceeded?.Invoke(content.Files.Paths.Length, max);
                return false;
            }
            if (!ClipboardFiles.Valid(content.Files, max)) return false;
            if(_fileOffer is null&&_remoteFilesReceived is null)throw new IOException("File clipboard receiver not configured");
            if(GetClipboardSequenceNumber()!=expectedVersion)return false;
            _remoteFilesReceived?.Invoke(content.Files.Own(),_fileClipboardVersion);
            _fileOffer?.Invoke(content.Files.Own());return true;
        }
        string marker=snapshot??("local:"+Guid.NewGuid().ToString("N"));
        string[]? publishedAbsolute=null;
        var prepared=new List<(uint Format,byte[] Bytes)>();
        if(content.Files is not null){publishedAbsolute=_clipboardFileRoot!.ResolveClipboard(content.Files);prepared.Add((15,ClipboardFileFormat.Encode(publishedAbsolute)));}
        if(content.Text is not null)prepared.Add((UnicodeText,Encoding.Unicode.GetBytes(content.Text+"\0")));
        if(content.Html is not null)prepared.Add((Format(ref _htmlFormat,"HTML Format"),HtmlClipboardFormat.Create(content.Html)));
        if(content.Png is not null)
        {
            byte[] normalized=NormalizePng(content.Png);prepared.Add((Format(ref _pngFormat,"PNG"),normalized));prepared.Add((17,ClipboardImageCodec.PngToDib(normalized)));
        }
        if(prepared.Count>0||content.ImageOffer is not null)prepared.Add((Format(ref _markerFormat,"RelaxDesk.ClipboardSnapshot"),StrictUtf8.GetBytes(marker+"\0")));
        var allocations=new List<(uint Format,nint Memory)>();
        try
        {
            foreach(var entry in prepared)allocations.Add((entry.Format,Allocate(entry.Bytes)));
            Desktop.EnsureInteractiveDesktop();if(!TryOpenClipboard())return false;
            try
            {
                if(GetClipboardSequenceNumber()!=expectedVersion)return false;
                if(!EmptyClipboard())return false;
                for(int index=0;index<allocations.Count;index++)
                {
                    var allocation=allocations[index];
                    if(SetClipboardData(allocation.Format,allocation.Memory)==0)
                    {
                        // Win32 has no transactional multi-format rollback. Clear
                        // partial formats and fail the optional feature, not input.
                        EmptyClipboard();throw new IOException("Clipboard multi-format commit unavailable");
                    }
                    allocations[index]=(allocation.Format,0);
                }
                if (content.ImageOffer is { } offer)
                {
                    try { RegisterDelayedImage(offer); }
                    catch (IOException) { EmptyClipboard(); throw; }
                }
            }
            finally{CloseClipboard();}
            // Windows synthesizes derived formats and finalizes the owner during
            // CloseClipboard. Reading the sequence while the clipboard is still
            // open returns a version that is about to change, which made the next
            // poll treat this write as a fresh local copy and re-sent it.
            writtenVersion=GetClipboardSequenceNumber();
            ClearVirtualFiles();
            _fileSources?.ClearLatest();
            _publishedMarker=prepared.Count==0?null:marker;
            _publishedText=content.Text is not null;_publishedTextDigest=content.Text is null?"":TextDigest(content.Text);
            _publishedHtml=content.Html is not null;_publishedHtmlDigest=content.Html is null?"":TextDigest(content.Html);
            _publishedPng=content.Png is not null;
            _publishedPngDigest=_publishedPng?Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(prepared.First(entry=>entry.Format==_pngFormat).Bytes)):"";
            _publishedFilePaths=publishedAbsolute??[];
            if(content.Files is not null){_publishedFileVersion=writtenVersion;_publishedFileMarker=marker;}
            else _publishedFileMarker=null;
            _cached=null;_richCached=null;_fileOffer?.Invoke(null);return true;
        }
        finally{foreach(var allocation in allocations)if(allocation.Memory!=0)GlobalFree(allocation.Memory);}
    }
}
