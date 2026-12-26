using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RelaxDesk.Core.Clipboard;

public sealed record ClipboardContent(string? Text=null,byte[]? Png=null,string? Html=null,bool Clear=false,ClipboardFiles? Files=null, Guid? ImageOffer=null)
{
    public override string ToString()=>"ClipboardContent (all content redacted)";
    public ClipboardContent Own()=>this with{Png=Png?.ToArray(),Files=Files?.Own()};
}
public enum ClipboardImageOperation { None, Request, Response }

public enum ClipboardWriteRole { Disabled, Viewer, Host }
public enum ClipboardWriteResult { Unknown, Written, Rejected }
public enum ClipboardTextOperation { None, Write, Written, Rejected }

public sealed record ClipboardContentUpdate(string Origin,long Revision,ClipboardContent Content,
    ClipboardImageOperation ImageOperation = ClipboardImageOperation.None,
    ClipboardTextOperation TextOperation = ClipboardTextOperation.None)
{
    public override string ToString()=>$"ClipboardContentUpdate revision={Revision} (all content redacted)";
}
public static class ClipboardContentRules
{
    // Text, HTML and images have no product-level byte cap. The constants below
    // only bound values that must fit an int-sized buffer or a PNG field; they
    // are far above any practical clipboard payload.
    public const int MaximumPngBytes=int.MaxValue-32*1024*1024,MaximumHtmlBytes=int.MaxValue-32*1024*1024,MaximumDimension=65535,MaximumPixels=(int.MaxValue-32*1024*1024)/4;
    internal static readonly UTF8Encoding Utf8=new(false,true);
    public static bool HtmlValid(string? html)
    {
        if(html is null||html.Length>MaximumHtmlBytes||html.Contains('\0'))return false;
        try{return Utf8.GetByteCount(html)<=MaximumHtmlBytes;}catch(EncoderFallbackException){return false;}catch(OverflowException){return false;}
    }
    public static bool Valid(ClipboardContent? content)=>content is not null&&(content.Clear?content.Text is null&&content.Png is null&&content.Html is null&&content.Files is null&&content.ImageOffer is null:content.Files is not null?ClipboardFiles.Valid(content.Files)&&content.Text is null&&content.Png is null&&content.Html is null&&content.ImageOffer is null:content.Text is not null||content.Png is not null||content.Html is not null||content.ImageOffer is not null)&&
        (content.Text is null||ClipboardTextProtocol.ValidText(content.Text))&&(content.Html is null||HtmlValid(content.Html))&&(content.Png is null||ClipboardPng.Valid(content.Png))&&
        (content.ImageOffer is null||(content.ImageOffer != Guid.Empty && content.Png is null));
    public static bool Valid(ClipboardContentUpdate? update)=>update is not null&&update.Revision>0&&Guid.TryParseExact(update.Origin,"N",out var id)&&update.Origin==id.ToString("N")&&Valid(update.Content);
    public static string Digest(ClipboardContent content)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> size=stackalloc byte[4];
        foreach(byte[]? part in new[]{content.Text is null?null:Utf8.GetBytes(content.Text),content.Png??content.ImageOffer?.ToByteArray(),content.Html is null?null:Utf8.GetBytes(content.Html),content.Files is null?null:System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(content.Files.Paths)})
        {BinaryPrimitives.WriteInt32LittleEndian(size,part?.Length??-1);hash.AppendData(size);if(part is not null)hash.AppendData(part);}
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

public sealed class ClipboardContentState
{
    public string Origin{get;}=Guid.NewGuid().ToString("N");
    private long _clock,_revision;
    private string _lastOrigin="",_digest="";
    public void Baseline(ClipboardContent content){if(!ClipboardContentRules.Valid(content))throw new InvalidDataException("Invalid clipboard baseline");_digest=ClipboardContentRules.Digest(content);}
    public ClipboardContentUpdate? ObserveLocal(ClipboardContent content, bool repeatImage = false, bool repeatText = false)
    {
        if (!ClipboardContentRules.Valid(content)) return null;
        string next = ClipboardContentRules.Digest(content);
        if (next == _digest && !(repeatImage && content.Png is not null) && !(repeatText && content.Text is not null))
            return null;
        _digest=next;_revision=_clock=checked(_clock+1);_lastOrigin=Origin;return new(Origin,_revision,content.Own());
    }
    internal void ObserveRevision(long incomingRevision) => _clock = Math.Max(_clock, incomingRevision);
    internal void ObserveLocalFileSelection()
    {
        _digest = "";
    }
    // A write this session just made may be observed again if Windows or a
    // clipboard manager bumps the sequence without changing the content. Keep
    // the digest baseline but never turn that observation into a new local copy.
    internal void ObserveEcho(ClipboardContent content)
    {
        if(ClipboardContentRules.Valid(content)) _digest=ClipboardContentRules.Digest(content);
    }
    public bool ShouldApply(ClipboardContentUpdate update)
    {
        if(!ClipboardContentRules.Valid(update))throw new InvalidDataException("Invalid clipboard update");
        ObserveRevision(update.Revision);return update.Origin!=Origin&&(update.Revision>_revision||update.Revision==_revision&&string.CompareOrdinal(update.Origin,_lastOrigin)>0);
    }
    public void Applied(ClipboardContentUpdate update){if(!ShouldApply(update))return;_revision=update.Revision;_lastOrigin=update.Origin;_digest=ClipboardContentRules.Digest(update.Content);}
}
