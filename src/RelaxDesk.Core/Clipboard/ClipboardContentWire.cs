using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Input;

namespace RelaxDesk.Core.Clipboard;

// Dedicated authenticated clipboard stream. Raw payload segments never enter
// the input control queue. Each header is bounded before any payload allocation.
public static class ClipboardContentWire
{
    public const string TextWriteCapability = "clipboard-text-write-v1";
    private const string Written = "clipboard-text-written-v1";
    private const string Rejected = "clipboard-text-rejected-v1";

    private sealed record Header(string Kind,long Sequence,string Origin,long Revision,int TextBytes,int PngBytes,int HtmlBytes,bool Clear,[property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]int? FilesBytes=null,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]Guid? ImageOffer=null);

    private static readonly JsonSerializerOptions Json=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    public const int MaximumHeaderBytes=2048;
    private const int WriteChunkBytes=16*1024;
    private static readonly TimeSpan DefaultIdleTimeout=TimeSpan.FromSeconds(10);

    private static TimeSpan IdleBudget(TimeSpan? timeout)
    {
        var budget=timeout??DefaultIdleTimeout;
        if(budget<=TimeSpan.Zero||budget>TimeSpan.FromSeconds(30))throw new ArgumentOutOfRangeException(nameof(timeout));
        return budget;
    }

    private static bool Size(int value,int maximum)=>value>=-1&&value<=maximum;
    public static async Task Write(Stream stream,ClipboardContentUpdate update,long sequence,CancellationToken ct=default,TimeSpan? transferTimeout=null)
    {
        var budget=IdleBudget(transferTimeout);
        if(sequence<=0||!ClipboardContentRules.Valid(update))throw new InvalidDataException("Invalid rich clipboard message");
        byte[]? text=update.Content.Text is null?null:ClipboardContentRules.Utf8.GetBytes(update.Content.Text),html=update.Content.Html is null?null:ClipboardContentRules.Utf8.GetBytes(update.Content.Html);
        byte[]? files=update.Content.Files is null?null:JsonSerializer.SerializeToUtf8Bytes(update.Content.Files.Paths);
        string kind = update.ImageOperation switch
        {
            ClipboardImageOperation.None => "clipboard-content-v2",
            ClipboardImageOperation.Request => "clipboard-image-request-v1",
            ClipboardImageOperation.Response => "clipboard-image-response-v1",
            _ => throw new InvalidDataException("Invalid clipboard image operation")
        };
        if (update.ImageOperation != ClipboardImageOperation.None && !ValidImageOperation(update))
            throw new InvalidDataException("Invalid clipboard image transfer");
        if (update.TextOperation != ClipboardTextOperation.None)
        {
            if (update.ImageOperation != ClipboardImageOperation.None || update.Origin == Guid.Empty.ToString("N"))
                throw new InvalidDataException("Invalid clipboard request");
            kind = update.TextOperation switch
            {
                ClipboardTextOperation.Write when InputProtocol.TextValid(update.Content.Text)
                    && update.Content == new ClipboardContent(Text: update.Content.Text) => TextWriteCapability,
                ClipboardTextOperation.Written when update.Content.Clear => Written,
                ClipboardTextOperation.Rejected when update.Content.Clear => Rejected,
                _ => throw new InvalidDataException("Invalid clipboard text operation")
            };
        }
        var metadata=new Header(kind,sequence,update.Origin,update.Revision,text?.Length??-1,update.Content.Png?.Length??-1,html?.Length??-1,update.Content.Clear,files?.Length,update.Content.ImageOffer);
        byte[] header=JsonSerializer.SerializeToUtf8Bytes(metadata,Json),length=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(length,header.Length);
        using var idle=CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            foreach(var part in new[]{length,header,text,update.Content.Png,html,files})
            {
                if(part is null)continue;
                for(int offset=0;offset<part.Length;)
                {
                    int count=Math.Min(WriteChunkBytes,part.Length-offset);
                    idle.CancelAfter(budget);
                    await stream.WriteAsync(part.AsMemory(offset,count),idle.Token);
                    offset+=count;
                }
            }
        }
        catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new IOException("Clipboard content write stalled");}
    }
    public static async Task<(long Sequence,ClipboardContentUpdate Update)> Read(Stream stream,CancellationToken ct=default,TimeSpan? transferTimeout=null)
        => (await ReadFrame(stream,false,ct,transferTimeout))!.Value;

    // Zero-length prefixes are heartbeat frames only on negotiated recovery links.
    internal static async Task WriteHeartbeat(Stream stream,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DefaultIdleTimeout);
        try{await stream.WriteAsync(new byte[4],deadline.Token);}
        catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new IOException("Clipboard heartbeat write stalled");}
    }

    internal static async Task<(long Sequence,ClipboardContentUpdate Update)?> ReadFrame(
        Stream stream,bool heartbeat,CancellationToken ct,TimeSpan? transferTimeout=null,bool delayedImages=false, Func<Guid,bool>? acceptsImageResponse=null, ClipboardWriteRole textWrites=ClipboardWriteRole.Disabled)
    {
        var budget=IdleBudget(transferTimeout);
        using var idle=CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Legacy sessions can remain idle indefinitely, but callers supplying
        // a read deadline also bound the wait for the first byte.
        if(heartbeat)idle.CancelAfter(transferTimeout ?? TimeSpan.FromSeconds(20));
        else if(transferTimeout is not null)idle.CancelAfter(budget);
        byte[] length=new byte[4];
        try
        {
            int first=await stream.ReadAsync(length.AsMemory(0,1),idle.Token);
            if(first==0)throw new EndOfStreamException();
        }
        catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new IOException(heartbeat ? "Clipboard heartbeat expired" : "Clipboard content read stalled");}
        async Task ReadPart(Memory<byte> remaining)
        {
            while(!remaining.IsEmpty)
            {
                idle.CancelAfter(budget);
                int count=await stream.ReadAsync(remaining,idle.Token);
                if(count==0)throw new EndOfStreamException();
                remaining=remaining[count..];
            }
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        try
        {
            await ReadPart(length.AsMemory(1));
            if(heartbeat&&BinaryPrimitives.ReadInt32LittleEndian(length)==0)return null;
            return await ReadBody(length,ReadPart,delayedImages,acceptsImageResponse,textWrites);
        }
        catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new IOException("Clipboard content read stalled");}
    }

    private static bool ValidImageOperation(ClipboardContentUpdate update) =>
        update.Revision == 1 && update.Content.Text is null && update.Content.Html is null &&
        update.Content.Files is null && update.Content.ImageOffer is null &&
        (update.ImageOperation != ClipboardImageOperation.Request || update.Content.Clear);

    private static async Task<(long Sequence,ClipboardContentUpdate Update)> ReadBody(byte[] length,Func<Memory<byte>,Task> read,bool delayedImages, Func<Guid,bool>? acceptsImageResponse, ClipboardWriteRole textWrites)
    {
        int size=BinaryPrimitives.ReadInt32LittleEndian(length);
        if(size is <2 or >MaximumHeaderBytes)throw new InvalidDataException("Invalid clipboard header length");
        byte[] bytes=new byte[size];await read(bytes);
        using(var document=JsonDocument.Parse(bytes))
        {
            if(document.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid clipboard header object");
            var names=document.RootElement.EnumerateObject().Select(property=>property.Name).ToArray();
            if(names.Distinct(StringComparer.Ordinal).Count()!=names.Length||
                new[]{"Kind","Sequence","Origin","Revision","TextBytes","PngBytes","HtmlBytes","Clear"}.Any(name=>!names.Contains(name))||
                (names.Contains("FilesBytes") && document.RootElement.GetProperty("FilesBytes").ValueKind!=JsonValueKind.Number)||
                (names.Contains("ImageOffer") && (!delayedImages || document.RootElement.GetProperty("ImageOffer").ValueKind!=JsonValueKind.String)))
                throw new InvalidDataException("Ambiguous clipboard header");
        }
        var header=JsonSerializer.Deserialize<Header>(bytes,Json);
        var textOperation = header?.Kind switch
        {
            TextWriteCapability when textWrites == ClipboardWriteRole.Host => ClipboardTextOperation.Write,
            Written when textWrites == ClipboardWriteRole.Viewer => ClipboardTextOperation.Written,
            Rejected when textWrites == ClipboardWriteRole.Viewer => ClipboardTextOperation.Rejected,
            _ => ClipboardTextOperation.None
        };
        if (textOperation != ClipboardTextOperation.None &&
            (header!.Origin == Guid.Empty.ToString("N") || header.FilesBytes != null || header.ImageOffer != null ||
             header.PngBytes != -1 || header.HtmlBytes != -1 ||
             (textOperation == ClipboardTextOperation.Write
                ? header.TextBytes is < 1 or > 4 * InputProtocol.MaximumTextUnits
                : header.TextBytes != -1)))
            throw new InvalidDataException("Invalid clipboard text header");
        var operation = header?.Kind switch
        {
            _ when textOperation != ClipboardTextOperation.None => ClipboardImageOperation.None,
            "clipboard-content-v2" => ClipboardImageOperation.None,
            "clipboard-image-request-v1" when delayedImages => ClipboardImageOperation.Request,
            "clipboard-image-response-v1" when delayedImages => ClipboardImageOperation.Response,
            _ => throw new InvalidDataException("Unexpected clipboard frame")
        };
        if(header is null||header.Sequence<=0||header.Revision<=0||!Guid.TryParseExact(header.Origin,"N",out var origin)||header.Origin!=origin.ToString("N")||!Size(header.TextBytes,ClipboardTextProtocol.MaximumBytes)||!Size(header.PngBytes,ClipboardContentRules.MaximumPngBytes)||!Size(header.HtmlBytes,ClipboardContentRules.MaximumHtmlBytes)||header.FilesBytes is <1 or >ClipboardFiles.MaximumBytes||header.FilesBytes is not null&&(header.TextBytes>=0||header.PngBytes>=0||header.HtmlBytes>=0||header.ImageOffer is not null)||
            delayedImages && operation == ClipboardImageOperation.None && header.PngBytes >= 0 ||
            header.ImageOffer == Guid.Empty || header.ImageOffer is not null && header.PngBytes >= 0 ||
            header.Clear!=(header.TextBytes<0&&header.PngBytes<0&&header.HtmlBytes<0&&header.FilesBytes is null&&header.ImageOffer is null) ||
            operation != ClipboardImageOperation.None && (header.Revision != 1 || header.TextBytes >= 0 ||
                header.HtmlBytes >= 0 || header.FilesBytes is not null || header.ImageOffer is not null ||
                operation == ClipboardImageOperation.Request && !header.Clear))throw new InvalidDataException("Invalid clipboard content header");
        if (operation == ClipboardImageOperation.Response && header.PngBytes >= 0 && acceptsImageResponse?.Invoke(origin) != true)
        {
            // The local paste may have expired in flight. Drain without
            // allocating the peer's announced image buffer.
            byte[] discard = new byte[Math.Min(header.PngBytes, WriteChunkBytes)];
            int remaining = header.PngBytes;
            while (remaining > 0)
            {
                int count = Math.Min(remaining, discard.Length);
                await read(discard.AsMemory(0, count));
                remaining -= count;
            }
            return (header.Sequence, new(header.Origin, header.Revision, new(Clear: true), operation));
        }
        async Task<byte[]?> Part(int count){if(count<0)return null;byte[] result=new byte[count];await read(result);return result;}
        byte[]? text=await Part(header.TextBytes),png=await Part(header.PngBytes),html=await Part(header.HtmlBytes),files=await Part(header.FilesBytes??-1);
        try
        {
            var update=new ClipboardContentUpdate(header.Origin,header.Revision,new(text is null?null:ClipboardContentRules.Utf8.GetString(text),png,html is null?null:ClipboardContentRules.Utf8.GetString(html),header.Clear,files is null?null:new ClipboardFiles(JsonSerializer.Deserialize<string[]>(files,Json)??[]),header.ImageOffer),operation,textOperation);
            if (textOperation == ClipboardTextOperation.Write && !InputProtocol.TextValid(update.Content.Text))
                throw new InvalidDataException("Invalid clipboard text payload");
            if(!ClipboardContentRules.Valid(update))throw new InvalidDataException("Invalid clipboard content payload");return(header.Sequence,update);
        }
        catch(System.Text.DecoderFallbackException){throw new InvalidDataException("Invalid clipboard content encoding");}
    }
}

// Each bound clipboard stream owns its own replay counter. Clipboard revision
// is the cross-direction Lamport value; it is not the transport sequence.
public sealed class ClipboardContentReceiver(AccessGate gate,Func<ClipboardContentUpdate,bool> receive)
{
    private readonly object _sync=new();
    private long _sequence;
    public bool TryAccept(long candidate,ClipboardContentUpdate update)
    {
        if(candidate<=0||!ClipboardContentRules.Valid(update)||update.TextOperation != ClipboardTextOperation.None)return false;
        var formats=ClipboardFormats.Granted(gate);if(!formats.Allows(update.Content))return false;
        var owned=update with{Content=update.Content.Own()};
        lock(_sync)
        {
            bool accepted=false;
            gate.TryExecuteFeature(formats.Permission(owned.Content),()=>
            {
                if(candidate<=_sequence||!ClipboardFormats.Granted(gate).Allows(owned.Content)||!receive(owned))return;
                _sequence=candidate;accepted=true;
            });
            return accepted;
        }
    }
}
