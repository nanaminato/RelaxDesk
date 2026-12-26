using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Clipboard;

static class ClipboardContentChecks
{
    private static byte[] Chunk(string type,byte[] body)
    {byte[] result=new byte[body.Length+12];BinaryPrimitives.WriteInt32BigEndian(result,body.Length);Encoding.ASCII.GetBytes(type).CopyTo(result,4);body.CopyTo(result,8);BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(body.Length+8),ClipboardPng.Crc(result.AsSpan(4,body.Length+4)));return result;}

    private static byte[] Png(byte red=10,int width=1,int height=1)
    {
        byte[] header=new byte[13];BinaryPrimitives.WriteInt32BigEndian(header,width);BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4),height);header[8]=8;header[9]=6;
        using var compressed=new MemoryStream();using(var zlib=new ZLibStream(compressed,CompressionLevel.Fastest,true))zlib.Write(new byte[]{0,red,20,30,255});
        return new byte[]{137,80,78,71,13,10,26,10}.Concat(Chunk("IHDR",header)).Concat(Chunk("IDAT",compressed.ToArray())).Concat(Chunk("IEND",[])).ToArray();
    }
    // Structurally valid PNG larger than the former 8 MiB image cap.
    private static byte[] BigPng()
    {
        const int width=1600,height=1600,stride=width*4+1;
        byte[] header=new byte[13];BinaryPrimitives.WriteInt32BigEndian(header,width);BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4),height);header[8]=8;header[9]=6;
        byte[] raw=new byte[stride*height];new Random(7).NextBytes(raw);for(int y=0;y<height;y++)raw[y*stride]=0;
        using var compressed=new MemoryStream();using(var zlib=new ZLibStream(compressed,CompressionLevel.Fastest,true))zlib.Write(raw);
        return new byte[]{137,80,78,71,13,10,26,10}.Concat(Chunk("IHDR",header)).Concat(Chunk("IDAT",compressed.ToArray())).Concat(Chunk("IEND",[])).ToArray();
    }

    private sealed class MemoryClipboard(ClipboardContent initial, long initialVersion = 1):IContentClipboard
    {
        private readonly object _sync=new();
        private ClipboardContent _content=initial.Own();
        private long _version=initialVersion;
        public Action? BeforeRead; public int Reads,Writes,WriteAttempts;public bool Busy,Fail,Disposed;public ClipboardFormats LastFormats;
        private bool _localFileSelection;
        public Func<Guid, Task<byte[]?>>? PullImage;
        public Guid? ImageOffer { get { lock (_sync) return _content.ImageOffer; } }
        public string? Text { get { lock (_sync) return _content.Text; } }
        public void ConfigureImagePull(Func<Guid, Task<byte[]?>> pull) => PullImage = pull;
        public bool IsCurrentImageSource(long candidate) { lock (_sync) return _version == candidate; }
        public void Copy(ClipboardContent value,bool files=false){lock(_sync){_content=value.Own();_localFileSelection=files;_version++;}}
        public bool TryRead(ClipboardFormats formats,out ClipboardContentSnapshot snapshot)
        {Interlocked.Exchange(ref BeforeRead,null)?.Invoke();lock(_sync){if(Fail)throw new IOException("private diagnostic must not escape");Reads++;LastFormats=formats;snapshot=new(_version,_localFileSelection?null:formats.Select(_content)?.Own(),_localFileSelection);return true;}}
        public bool TryWrite(ClipboardContent value,long expectedVersion,out long writtenVersion)
        {lock(_sync){WriteAttempts++;writtenVersion=_version;if(Busy||_version!=expectedVersion)return false;Writes++;_content=value.Own();_localFileSelection=false;writtenVersion=++_version;return true;}}
        public void Dispose()=>Disposed=true;
    }

    private sealed class IdleStream(bool prefix=false):Stream
    {
        private int _reads;public bool Disposed;
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>true;public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default){if(prefix&&_reads++==0){buffer.Span[0]=1;return 1;}await Task.Delay(Timeout.Infinite,cancellationToken);return 0;}
        public override void Flush(){}public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count){}
        protected override void Dispose(bool disposing){Disposed=true;base.Dispose(disposing);}
    }

    private sealed class SlowStream(byte[] data):MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
        {
            await Task.Delay(25,ct);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length,4096)],ct);
        }
    }

    private sealed class SlowWriter:MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken ct=default)
        {
            await Task.Delay(60,ct);
            await base.WriteAsync(buffer,ct);
        }
    }

    private static async Task Until(Func<bool> predicate)
    {using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));while(!predicate())await Task.Delay(10,timeout.Token);}

    private static async Task<(TcpClient Host,TcpClient Viewer)> ConnectPair(CancellationToken ct)
    {
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var viewer=new TcpClient { NoDelay=true };
        try
        {
            await viewer.ConnectAsync((IPEndPoint)listener.LocalEndpoint,ct);
            var host=await listener.AcceptTcpClientAsync(ct);
            host.NoDelay=true;
            return(host,viewer);
        }
        catch{viewer.Dispose();throw;}
    }

    private static async Task CheckTextReceipts(Action<bool> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var (first, second) = await ConnectPair(ct);
        using var host = first;
        using var viewer = second;
        var a = new MemoryClipboard(new(Text: "original"));
        var b = new MemoryClipboard(new(Text: "baseline"));
        var hostGate = new AccessGate();
        var viewerGate = new AccessGate();
        hostGate.Approve(SessionCapabilities.All);
        viewerGate.Approve(SessionCapabilities.All);
        await using var receiving = new ClipboardContentSession(host.GetStream(), () => a, hostGate, ct,
            pollMilliseconds: 10, textWrites: ClipboardWriteRole.Host);
        await using var sending = new ClipboardContentSession(viewer.GetStream(), () => b, viewerGate, ct,
            pollMilliseconds: 10, textWrites: ClipboardWriteRole.Viewer);
        await Until(() => a.Reads > 0 && b.Reads > 0 && sending.CanWriteText);
        using var release = new ManualResetEventSlim();
        a.BeforeRead = () => release.Wait(ct);
        await Until(() => a.BeforeRead == null);
        var pending = sending.WriteTextAsync("editor");
        await Task.Delay(60, ct);
        check(!pending.IsCompleted && a.Writes == 0);
        b.Copy(new(Text: "new local copy"));
        release.Set();
        check(await pending == ClipboardWriteResult.Written);
        await Until(() => a.Text == "new local copy");
        check(b.Text == "new local copy" && b.Writes == 0);
        a.Busy = true;
        int attempts = a.WriteAttempts;
        check(await sending.WriteTextAsync("busy") == ClipboardWriteResult.Rejected);
        await Task.Delay(80, ct);
        check(a.WriteAttempts == attempts + 1);
        a.Busy = false;
        release.Reset();
        a.BeforeRead = () => release.Wait(ct);
        await Until(() => a.BeforeRead == null);
        var revoked = sending.WriteTextAsync("revoked");
        hostGate.RevokeFeature(SessionCapabilities.ClipboardText);
        release.Set();
        check(await revoked == ClipboardWriteResult.Rejected && a.WriteAttempts == attempts + 1);
        viewerGate.RevokeFeature(SessionCapabilities.ClipboardText);
        check(await sending.WriteTextAsync("denied") == ClipboardWriteResult.Rejected);
    }

    private static async Task CheckLateTextReceipts(Action<bool> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var (first, second) = await ConnectPair(ct);
        var (third, fourth) = await ConnectPair(ct);
        using var peer = first;
        using var viewer = second;
        using var replacement = third;
        using var rebound = fourth;
        var gate = new AccessGate();
        gate.Approve(SessionCapabilities.All);
        var memory = new MemoryClipboard(new(Text: "unchanged"));
        await using var session = new ClipboardContentSession(viewer.GetStream(), () => memory, gate, ct,
            pollMilliseconds: 10, reattach: _ => Task.FromResult<Stream?>(rebound.GetStream()),
            textWrites: ClipboardWriteRole.Viewer);
        async Task<ClipboardContentUpdate> ReadRequest(Stream stream)
        {
            while (true)
            {
                var frame = await ClipboardContentWire.ReadFrame(stream, true, ct, textWrites: ClipboardWriteRole.Host);
                if (frame != null) return frame.Value.Update;
            }
        }
        Task Ack(Stream stream, ClipboardContentUpdate request, long sequence) =>
            ClipboardContentWire.Write(stream, new(request.Origin, request.Revision, new(Clear: true),
                TextOperation: ClipboardTextOperation.Written), sequence, ct);
        await Until(() => session.CanWriteText);
        check(await session.WriteTextAsync(new string('a', 1025)) == ClipboardWriteResult.Rejected);
        var lost = session.WriteTextAsync("first");
        var stale = await ReadRequest(peer.GetStream());
        check(stale.TextOperation == ClipboardTextOperation.Write);
        peer.Client.Shutdown(SocketShutdown.Both);
        check(await lost == ClipboardWriteResult.Unknown);
        await Until(() => session.CanWriteText && !session.FileFallbackActive && rebound.GetStream().CanRead);
        var stream = replacement.GetStream();
        var delayed = session.WriteTextAsync("second");
        var request = await ReadRequest(stream);
        check(request.Content.Text == "second" && request.Revision > stale.Revision && request.Origin != stale.Origin);
        await Ack(stream, stale, 1);
        await Ack(stream, request with { Origin = stale.Origin }, 2);
        await Ack(stream, request with { Revision = stale.Revision }, 3);
        check(await delayed == ClipboardWriteResult.Unknown); // real deadline, no retry
        var final = session.WriteTextAsync("third");
        var current = await ReadRequest(stream);
        check(current.Content.Text == "third");
        await Ack(stream, request, 4);
        await Task.Delay(60, ct);
        check(!final.IsCompleted);
        await Ack(stream, current, 5);
        await Ack(stream, current, 6);
        check(await final == ClipboardWriteResult.Written && memory.Writes == 0 && memory.Text == "unchanged");

        using var wire = new MemoryStream();
        await ClipboardContentWire.Write(wire, current, 1, ct);
        foreach (var role in new[] { ClipboardWriteRole.Disabled, ClipboardWriteRole.Viewer })
        {
            wire.Position = 0;
            try { await ClipboardContentWire.ReadFrame(wire, false, ct, textWrites: role); check(false); }
            catch (InvalidDataException) { check(true); }
        }
    }

    private static async Task CheckDelayedImages(Action<bool> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (senderSocket, receiverSocket) = await ConnectPair(timeout.Token);
        using var sender = senderSocket;
        using var receiver = receiverSocket;
        var a = new MemoryClipboard(new(Text: "initial A"));
        var b = new MemoryClipboard(new(Text: "initial B"));
        var aGate = new AccessGate();
        var bGate = new AccessGate();
        aGate.Approve(SessionCapabilities.All);
        bGate.Approve(SessionCapabilities.All);
        var senderTraffic = new TrafficAccountingStream(sender.GetStream(), leaveOpen: true);
        await using var sending = new ClipboardContentSession(senderTraffic, () => a, aGate, timeout.Token,
            pollMilliseconds: 10, delayedImages: true);
        await using var receiving = new ClipboardContentSession(receiver.GetStream(), () => b, bGate, timeout.Token,
            pollMilliseconds: 10, delayedImages: true);
        await Until(() => a.Reads > 0 && b.Reads > 0);

        var image = BigPng();
        a.Copy(new(Text: "text arrives eagerly", Png: image));
        await Until(() => b.ImageOffer is not null);
        Guid offer = b.ImageOffer!.Value;
        check(b.Text == "text arrives eagerly" && senderTraffic.Snapshot().WrittenBytes < 8192);
        check((await b.PullImage!(offer))?.SequenceEqual(image) == true);
        check(senderTraffic.Snapshot().WrittenBytes >= image.Length);

        a.Copy(new(Png: Png(71)));
        await Until(() => b.ImageOffer != offer && b.ImageOffer is not null);
        var stale = b.ImageOffer!.Value;
        a.Copy(new(Text: "replacement"));
        await Until(() => b.Text == "replacement");
        check(await b.PullImage!(stale) is null);
        b.Copy(new(Png: Png(72)));
        await Until(() => a.ImageOffer is not null);
        check((await a.PullImage!(a.ImageOffer!.Value))?.SequenceEqual(Png(72)) == true);
        b.Copy(new(Png: Png(72)));
        Guid first = a.ImageOffer!.Value;
        await Until(() => a.ImageOffer != first && a.ImageOffer is not null);
        bGate.RevokeFeature(SessionCapabilities.ClipboardImage);
        check(await a.PullImage!(a.ImageOffer!.Value) is null);
    }

    private static async Task CheckRecoveryStopsAfterAuthenticationFailure(Action<bool> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        var (first, second) = await ConnectPair(ct);
        using var local = first;
        using var peer = second;
        var gate = new AccessGate();
        gate.Approve(SessionCapabilities.All);
        int attempts = 0;
        await using var session = new ClipboardContentSession(local.GetStream(), () => new MemoryClipboard(new(Text: "baseline")),
            gate, ct, reattach: _ =>
            {
                attempts++;
                throw new AuthenticationException("Fixture peer identity changed");
            });
        peer.Close();
        await session.Completion.WaitAsync(ct);
        check(attempts == 1 && !ClipboardFormats.Granted(gate).Any);
    }

    private static async Task CheckRecovery(Action<bool> check)
    {
        const string powerShellPipeline = """
                                          Get-ChildItem "$env:LOCALAPPDATA\RelaxDesk\logs" -Filter *.log |
                                            Select-String 'backend=|capture_fallback|capture_compatibility|dxgi_changes|remote-cursor-create-fallback' |
                                            Select-Object -Last 20
                                          """;
        string lfPipeline = powerShellPipeline.ReplaceLineEndings("\n");
        string crlfPipeline = powerShellPipeline.ReplaceLineEndings("\r\n") + "\r\n";
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct=timeout.Token;
        var (hostSocket,viewerSocket)=await ConnectPair(ct);
        using var firstHost=hostSocket;
        using var firstViewer=viewerSocket;
        var (nextHostSocket,nextViewerSocket)=await ConnectPair(ct);
        using var nextHost=nextHostSocket;
        using var nextViewer=nextViewerSocket;
        var allowAttach=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostGate=new AccessGate();
        var viewerGate=new AccessGate();
        hostGate.Approve(SessionCapabilities.All);
        viewerGate.Approve(SessionCapabilities.All);
        var host=new MemoryClipboard(new(Text:"initial host"));
        var viewer=new MemoryClipboard(new(Text:"initial viewer"));
        int hostCreates=0,viewerCreates=0,attempts=0;
        var hostLog=new ConcurrentQueue<string>();
        var firstHostTraffic=new TrafficAccountingStream(firstHost.GetStream());
        await using var left=new ClipboardContentSession(firstHostTraffic,()=>{hostCreates++;return host;},hostGate,ct,hostLog.Enqueue,10,
            reattach:async token=>
            {
                if(Interlocked.Increment(ref attempts)==1)throw new IOException("fixture connection failed");
                await allowAttach.Task.WaitAsync(token);
                return nextHost.GetStream();
            });
        await using var right=new ClipboardContentSession(firstViewer.GetStream(),()=>{viewerCreates++;return viewer;},viewerGate,ct,pollMilliseconds:10,
            reattach:async token=>{await allowAttach.Task.WaitAsync(token);return nextViewer.GetStream();});
        await Until(()=>host.Reads>=2&&viewer.Reads>=2);
        while(firstHostTraffic.WrittenBytes==0)await Task.Delay(20,ct);
        check(firstHostTraffic.WrittenBytes==4&&viewer.Writes==0);
        host.Copy(new(Text:lfPipeline));
        await Until(()=>viewer.Writes==1);
        viewer.TryRead(new(true,false,false,false),out var viewerPaste);
        check(string.Equals(viewerPaste.Content?.Text,lfPipeline,StringComparison.Ordinal));
        firstHost.Client.Shutdown(SocketShutdown.Both);
        check(await left.FileFallback.WaitAsync(ct)&&await right.FileFallback.WaitAsync(ct));
        check(left.FileFallbackActive&&right.FileFallbackActive);
        int reads=host.Reads;
        host.Copy(new(Text:crlfPipeline));
        await Until(()=>host.Reads>=reads+2);
        await Until(()=>hostLog.Any(entry=>entry.Contains("clipboard_rich_recovery_retry")));
        allowAttach.SetResult();
        await Until(()=>viewer.Writes==2);
        viewer.TryRead(new(true,false,false,false),out viewerPaste);
        check(string.Equals(viewerPaste.Content?.Text,crlfPipeline,StringComparison.Ordinal));
        viewer.Copy(new(Text:lfPipeline));
        await Until(()=>host.Writes==1);
        host.TryRead(new(true,false,false,false),out var hostPaste);
        check(string.Equals(hostPaste.Content?.Text,lfPipeline,StringComparison.Ordinal));
        byte[] recoveredImage=Png(70);
        viewer.Copy(new(Html:"<b>recovered HTML</b>",Png:recoveredImage));
        await Until(()=>host.Writes==2);
        host.TryRead(new(true,true,true,true),out var after);
        if(after.Content?.Html!="<b>recovered HTML</b>"||after.Content.Png?.SequenceEqual(recoveredImage)!=true)
            throw new IOException("Unexpected recovered fixture clipboard formats");
        check(true);
        check(hostCreates==1&&viewerCreates==1&&attempts==2&&!left.FileFallbackActive&&!right.FileFallbackActive);
        check(ClipboardFormats.Granted(hostGate).Files&&ClipboardFormats.Granted(viewerGate).Image);
        right.Stop();
        await right.Completion.WaitAsync(ct);
        check(viewer.Disposed&&!ClipboardFormats.Granted(viewerGate).Any);
    }

    public static async Task<int> Run()
    {
        int count=0;void Check(bool value){if(!value)throw new IOException($"Rich clipboard contract {count+1} failed");count++;}
        void Reject(Action operation){try{operation();throw new Exception("Malformed rich clipboard accepted");}catch(InvalidDataException){count++;}}
        var png=Png();Check(ClipboardPng.Valid(png));Check(ClipboardPng.ValidPixelStream(png));Check(!ClipboardPng.ValidPixelStream(Png(width:2)));Check(!ClipboardPng.Valid(Png(width:65536)));Check(!ClipboardPng.Valid(Png(width:65535,height:65535)));
        var crc=png.ToArray();crc[^1]^=1;Check(!ClipboardPng.Valid(crc));Check(!ClipboardPng.Valid(png[..^1]));Check(!ClipboardPng.Valid(png.Concat(new byte[1]).ToArray()));
        var metadata=png[..33].Concat(Chunk("tEXt",Encoding.UTF8.GetBytes("private metadata"))).Concat(png[33..]).ToArray();Check(ClipboardPng.Valid(metadata));Check(ClipboardPng.WithoutMetadata(metadata).SequenceEqual(png));
        foreach(string type in new[]{"acTL","fcTL","fdAT","ABCD"})Check(!ClipboardPng.Valid(png[..33].Concat(Chunk(type,new byte[8])).Concat(png[33..]).ToArray()));
        Check(!ClipboardContentRules.Valid(new ClipboardContent()));Check(!ClipboardContentRules.Valid(new ClipboardContent(Text:"\0")));Check(!ClipboardContentRules.Valid(new ClipboardContent(Html:"\uD800")));
        Check(ClipboardContentRules.Valid(new ClipboardContent(Html:new string('中',200_000))));
        Check(ClipboardTextProtocol.ValidText(new string('x',200_000)));
        Check(ClipboardContentRules.Valid(new ClipboardContent(Clear:true)));Check(!ClipboardContentRules.Valid(new ClipboardContent(Text:"",Clear:true)));
        foreach(string html in new[]{"","<b>中文 😀</b>","<p>日本語</p>\r\n<a href=\"https://example.invalid/\">link</a>","<!--StartFragment-->literal<!--EndFragment-->"})
        {
            byte[] bytes=HtmlClipboardFormat.Create(html);Check(HtmlClipboardFormat.TryRead(bytes,out string? result)&&result==html);
            string ascii=Encoding.UTF8.GetString(bytes);var invalid=Encoding.UTF8.GetBytes(ascii.Replace("StartFragment:","OtherFragment:",StringComparison.Ordinal));Check(!HtmlClipboardFormat.TryRead(invalid,out _));
            Check(!HtmlClipboardFormat.TryRead(bytes[..20],out _));
        }
        string unicode="<b>中文😀</b>";byte[] cf=HtmlClipboardFormat.Create(unicode);int marker=Encoding.UTF8.GetString(cf).IndexOf("StartFragment:",StringComparison.Ordinal);var changed=cf.ToArray();Encoding.ASCII.GetBytes("9999999999").CopyTo(changed,marker+14);Check(!HtmlClipboardFormat.TryRead(changed,out _));
        Reject(()=>HtmlClipboardFormat.Create("\0"));
        string origin=Guid.NewGuid().ToString("N");var content=new ClipboardContent("中文\r\n",png,"<b>日本語</b>");var update=new ClipboardContentUpdate(origin,1,content);
        using(var stream=new MemoryStream())
        {
            await ClipboardContentWire.Write(stream,update,7);await ClipboardContentWire.Write(stream,update with{Revision=2},8);stream.Position=0;
            var first=await ClipboardContentWire.Read(stream);Check(first.Sequence==7&&first.Update.Content.Text==content.Text&&first.Update.Content.Html==content.Html&&first.Update.Content.Png!.SequenceEqual(png));
            Check((await ClipboardContentWire.Read(stream)).Sequence==8&&stream.Position==stream.Length);
        }
        using(var stream=new MemoryStream()){await ClipboardContentWire.Write(stream,new(origin,3,new(Clear:true)),9);stream.Position=0;Check((await ClipboardContentWire.Read(stream)).Update.Content is{Clear:true,Text:null,Png:null,Html:null});}
        // No 64 KiB text / 8 MiB image cap on the session wire either.
        string bigText=new string('文',100_000);byte[] bigPng=BigPng();Check(ClipboardContentRules.Valid(new ClipboardContent(Text:bigText,Png:bigPng)));
        Check(bigPng.Length>8*1024*1024);
        using(var stream=new MemoryStream())
        {
            await ClipboardContentWire.Write(stream,new(origin,4,new(Text:bigText)),10);
            await ClipboardContentWire.Write(stream,new(origin,5,new(Png:bigPng)),11);
            stream.Position=0;
            var bigTextFrame=await ClipboardContentWire.Read(stream);Check(bigTextFrame.Update.Content.Text==bigText);
            var bigPngFrame=await ClipboardContentWire.Read(stream);Check(bigPngFrame.Update.Content.Png!.SequenceEqual(bigPng)&&stream.Position==stream.Length);
        }
        async Task RejectWire(byte[] bytes)
        {try{await ClipboardContentWire.Read(new MemoryStream(bytes));throw new Exception("Malformed wire accepted");}catch(Exception error)when(error is InvalidDataException or EndOfStreamException or JsonException){count++;}}
        await RejectWire([255,255,255,127]);await RejectWire([0,0,0,0]);
        foreach(string json in new[]{"{}","{\"Kind\":\"clipboard-content-v2\",\"Sequence\":1,\"Origin\":\""+origin+"\",\"Revision\":1,\"TextBytes\":-1,\"PngBytes\":99999999,\"HtmlBytes\":-1}","{\"Kind\":\"clipboard-content-v2\",\"Sequence\":1,\"Origin\":\""+origin+"\",\"Revision\":1,\"TextBytes\":0,\"PngBytes\":-1,\"HtmlBytes\":-1,\"TextBytes\":0}"})
        {byte[] body=Encoding.UTF8.GetBytes(json),bytes=new byte[body.Length+4];BinaryPrimitives.WriteInt32LittleEndian(bytes,body.Length);body.CopyTo(bytes,4);await RejectWire(bytes);}
        foreach(var lengths in new[]{(-1,ClipboardContentRules.MaximumPngBytes+1,-1),(-2,-1,0),(-1,-1,-1),(0,-1,-1)})
        {
            byte[] body=JsonSerializer.SerializeToUtf8Bytes(new{Kind="clipboard-content-v2",Sequence=1,Origin=origin,Revision=1,TextBytes=lengths.Item1,PngBytes=lengths.Item2,HtmlBytes=lengths.Item3,Clear=false});
            byte[] framed=new byte[body.Length+4];BinaryPrimitives.WriteInt32LittleEndian(framed,body.Length);body.CopyTo(framed,4);
            if(lengths==(0,-1,-1)){byte[] partial=framed.Concat(new byte[0]).ToArray();using var stream=new MemoryStream(partial);Check((await ClipboardContentWire.Read(stream)).Update.Content.Text=="");}else await RejectWire(framed);
        }
        var a=new ClipboardContentState();var b=new ClipboardContentState();a.Baseline(content);b.Baseline(content);Check(a.ObserveLocal(content)==null);
        var left=a.ObserveLocal(new(Html:"left"))!;var right=b.ObserveLocal(new(Html:"right"))!;if(a.ShouldApply(right))a.Applied(right);if(b.ShouldApply(left))b.Applied(left);
        var winner=string.CompareOrdinal(left.Origin,right.Origin)>0?left:right;Check(a.ObserveLocal(winner.Content)==null&&b.ObserveLocal(winner.Content)==null);Check(!a.ShouldApply(winner));
        var copy=content.Own();copy.Png![0]=0;Check(content.Png![0]==137);Check(!update.ToString().Contains("日本語")&&!content.ToString().Contains("中文"));
        var access=new AccessGate();int deliveries=0;var receiver=new ClipboardContentReceiver(access,_=>{deliveries++;return true;});var htmlUpdate=new ClipboardContentUpdate(origin,1,new(Html:"payload"));
        Check(!receiver.TryAccept(1,htmlUpdate));access.Approve([SessionCapabilities.ClipboardHtml]);Check(receiver.TryAccept(1,htmlUpdate));Check(!receiver.TryAccept(1,htmlUpdate));
        Check(!receiver.TryAccept(2,update));Check(receiver.TryAccept(2,new(origin,2,new(Clear:true))));Check(deliveries==2);
        Check(access.Accept(new("input",1,Code:65)));access.RevokeFeature(SessionCapabilities.ClipboardHtml);Check(!receiver.TryAccept(3,htmlUpdate));Check(access.Accept(new("input",2,Code:65)));
        var concurrentGate=new AccessGate();concurrentGate.Approve([SessionCapabilities.ClipboardHtml]);using var callbackEntered=new ManualResetEventSlim();using var releaseCallback=new ManualResetEventSlim();
        var concurrentReceiver=new ClipboardContentReceiver(concurrentGate,_=>{callbackEntered.Set();if(!releaseCallback.Wait(TimeSpan.FromSeconds(2)))throw new IOException("Test callback timeout");return true;});
        var delivery=Task.Run(()=>concurrentReceiver.TryAccept(1,htmlUpdate));await Until(()=>callbackEntered.IsSet);var revocation=Task.Run(()=>concurrentGate.RevokeFeature(SessionCapabilities.ClipboardHtml));await Task.Delay(30);Check(!revocation.IsCompleted);releaseCallback.Set();Check(await delivery);await revocation;Check(!concurrentReceiver.TryAccept(2,htmlUpdate));
        var ownedGate=new AccessGate();ownedGate.Approve([SessionCapabilities.ClipboardImage]);ClipboardContentUpdate? retained=null;var ownedReceiver=new ClipboardContentReceiver(ownedGate,value=>{retained=value;return true;});byte[] original=Png();Check(ownedReceiver.TryAccept(1,new(origin,1,new(Png:original))));original[0]=0;Check(retained!.Content.Png![0]==137);
        int constructed=0;var denied=new AccessGate();await using(var worker=new ClipboardContentSynchronizer(()=>{constructed++;return new MemoryClipboard(content);},denied,_=>throw new Exception("Unauthorized send"),default,pollMilliseconds:10)){await worker.Completion.WaitAsync(TimeSpan.FromSeconds(2));}Check(constructed==0);
        var gate=new AccessGate();gate.Approve([SessionCapabilities.ClipboardImage,SessionCapabilities.ClipboardHtml]);var memory=new MemoryClipboard(content);var sent=new ConcurrentQueue<ClipboardContentUpdate>();
        await using(var worker=new ClipboardContentSynchronizer(()=>memory,gate,sent.Enqueue,default,pollMilliseconds:10))
        {
            await Until(()=>memory.Reads>=2);Check(sent.IsEmpty);Check(!worker.Receive(new(origin,10,new(Text:"not allowed"))));
            memory.Copy(new("private local text",Png(11),"<i>new</i>"));await Until(()=>sent.Count==1);Check(sent.TryPeek(out var observed)&&observed.Content.Text is null&&observed.Content.Html=="<i>new</i>"&&observed.Content.Png is not null);
            var remote=new ClipboardContentUpdate(origin,100,new(Png:Png(12),Html:"<b>remote</b>"));Check(worker.Receive(remote));await Until(()=>memory.Writes==1);memory.Copy(remote.Content);await Task.Delay(40);Check(sent.Count==1);
            Check(worker.Receive(remote with{Revision=101}));await Task.Delay(40);Check(memory.Writes==1);Check(worker.Receive(remote with{Revision=99,Content=new(Html:"stale")}));await Task.Delay(40);Check(memory.Writes==1);
            gate.RevokeFeature(SessionCapabilities.ClipboardImage);await Until(()=>!memory.LastFormats.Image);Check(!worker.Receive(remote));
            memory.Copy(new(Png:Png(13),Html:"new HTML only"));await Until(()=>sent.Count==2);Check(sent.Last().Content is{Png:null,Text:null,Html:"new HTML only"});
            gate.RevokeFeature(SessionCapabilities.ClipboardHtml);await worker.Completion.WaitAsync(TimeSpan.FromSeconds(2));Check(memory.Disposed&&gate.Approved);
        }
        foreach(bool localFile in new[]{false,true})
        {
            var collisionGate=new AccessGate();
            collisionGate.Approve([SessionCapabilities.ClipboardText,SessionCapabilities.ClipboardFiles,SessionCapabilities.FileTransfer]);
            var collision=new MemoryClipboard(new(Text:"same local text"));
            var collisionSent=new ConcurrentQueue<ClipboardContentUpdate>();
            var collisions=new ConcurrentQueue<string>();
            await using var worker=new ClipboardContentSynchronizer(()=>collision,collisionGate,collisionSent.Enqueue,default,collisions.Enqueue,10);
            await Until(()=>collision.Reads>=2);
            using var reading=new ManualResetEventSlim();
            using var resumeRead=new ManualResetEventSlim();
            Volatile.Write(ref collision.BeforeRead,()=>{
                reading.Set();
                if(!resumeRead.Wait(TimeSpan.FromSeconds(3)))throw new TimeoutException("Test clipboard read stalled");
            });
            await Until(()=>reading.IsSet);
            Check(worker.Receive(new(origin,100,new(Text:"waiting remote update"))));
            collision.Copy(new(Text:localFile?"same local text":"new local text"),localFile);
            int reads=collision.Reads;
            resumeRead.Set();
            await Until(()=>collision.Reads>=reads+2);
            Check(collision.Writes==0);
            Check(localFile?collisionSent.IsEmpty:collisionSent.Single().Revision>100);
            Check(collisions.Single().Contains("queued_remote_revision=100"));
            if(localFile)
            {
                Check(worker.Receive(new(origin,101,new(Text:"next remote copy"))));
                await Until(()=>collision.Writes==1);
            }
        }

        var busyGate=new AccessGate();busyGate.Approve([SessionCapabilities.ClipboardHtml]);var busy=new MemoryClipboard(new(Html:"initial")){Busy=true};var messages=new ConcurrentQueue<string>();
        await using(var worker=new ClipboardContentSynchronizer(()=>busy,busyGate,_=>{},default,messages.Enqueue,10))
        {await Until(()=>busy.Reads>=2);Check(worker.Receive(new(origin,1,new(Html:"private retry"))));await Until(()=>busy.WriteAttempts==8);await Task.Delay(40);Check(busy.Writes==0&&messages.Count==1&&!messages.Single().Contains("private retry"));}
        Check(busy.Disposed);
        var recopyGate = new AccessGate();
        recopyGate.Approve([SessionCapabilities.ClipboardText]);
        var recopy = new MemoryClipboard(new(Text: "text already on the Viewer clipboard"));
        var recopied = new ConcurrentQueue<ClipboardContentUpdate>();
        await using (var worker = new ClipboardContentSynchronizer(() => recopy, recopyGate, recopied.Enqueue,
            default, pollMilliseconds: 10))
        {
            await Until(() => recopy.Reads >= 2);
            Check(recopied.IsEmpty);
            recopy.Copy(new(Text: "text already on the Viewer clipboard"));
            await Until(() => recopied.Count == 1);
            Check(recopied.Single().Content.Text == "text already on the Viewer clipboard");
            int reads = recopy.Reads;
            recopy.Copy(new(Text: "text already on the Viewer clipboard"));
            await Until(() => recopy.Reads >= reads + 3);
            Check(recopied.Count == 1);
        }
        var initialGate=new AccessGate();initialGate.Approve([SessionCapabilities.ClipboardText]);var initialMemory=new MemoryClipboard(new(Clear:true), initialVersion: 0);using var entered=new ManualResetEventSlim();using var proceed=new ManualResetEventSlim();
        await using(var worker=new ClipboardContentSynchronizer(()=>{entered.Set();if(!proceed.Wait(TimeSpan.FromSeconds(2)))throw new IOException("test start timeout");return initialMemory;},initialGate,_=>throw new IOException("Unexpected initial dump"),default,pollMilliseconds:10))
        {await Until(()=>entered.IsSet);Check(worker.Receive(new(origin,1,new(Text:"first remote paste"))));proceed.Set();await Until(()=>initialMemory.Writes==1);Check(initialMemory.WriteAttempts==1&&initialMemory.Text=="first remote paste");}
        var failedGate=new AccessGate();failedGate.Approve([SessionCapabilities.ClipboardHtml]);var failed=new MemoryClipboard(new(Html:"x")){Fail=true};
        await using(var worker=new ClipboardContentSynchronizer(()=>failed,failedGate,_=>{},default,messages.Enqueue,10)){await worker.Completion.WaitAsync(TimeSpan.FromSeconds(2));}
        Check(failed.Disposed&&!failedGate.Allows(SessionCapabilities.ClipboardHtml)&&failedGate.Approved);Check(messages.All(value=>!value.Contains("private diagnostic")));
        var parentGate=new AccessGate();parentGate.Approve([SessionCapabilities.ClipboardHtml]);var parentMemory=new MemoryClipboard(new(Html:"baseline"));using var parent=new CancellationTokenSource();using var idle=new IdleStream();
        await using(var link=new ClipboardContentSession(idle,()=>parentMemory,parentGate,parent.Token,pollMilliseconds:10))
        {
            await Until(()=>parentMemory.Reads>=2);parent.Cancel();await link.Completion.WaitAsync(TimeSpan.FromSeconds(2));
            Check(parentGate.Allows(SessionCapabilities.ClipboardHtml)&&parentMemory.Disposed&&idle.Disposed);
        }
        Check(parentGate.Approved&&!parentGate.Allows(SessionCapabilities.ClipboardHtml));
        var stoppedGate=new AccessGate();stoppedGate.Approve([SessionCapabilities.ClipboardImage]);var stoppedMemory=new MemoryClipboard(new(Clear:true));using var stoppedStream=new IdleStream();
        await using(var link=new ClipboardContentSession(stoppedStream,()=>stoppedMemory,stoppedGate,default,pollMilliseconds:10))
        {await Until(()=>stoppedMemory.Reads>=2);link.Stop();await link.Completion.WaitAsync(TimeSpan.FromSeconds(2));Check(!stoppedGate.Allows(SessionCapabilities.ClipboardImage)&&stoppedGate.Approved&&stoppedMemory.Disposed);}
        using(var slowWriter=new SlowWriter())
        {
            var slowUpdate=new ClipboardContentUpdate(origin,8,new(Text:new string('x',65_536)));
            var idleBudget=TimeSpan.FromMilliseconds(250);
            await ClipboardContentWire.Write(slowWriter,slowUpdate,1,transferTimeout:idleBudget);
            using var slowReader=new SlowStream(slowWriter.ToArray());
            Check((await ClipboardContentWire.Read(slowReader,transferTimeout:idleBudget)).Update==slowUpdate);
        }
        var eofGate=new AccessGate();eofGate.Approve([SessionCapabilities.ClipboardFiles,SessionCapabilities.FileTransfer,SessionCapabilities.ClipboardText]);
        var eofMemory=new MemoryClipboard(new(Text:"initial"));var eofMessages=new ConcurrentQueue<string>();
        using(var eof=new MemoryStream())
        await using(var link=new ClipboardContentSession(eof,()=>eofMemory,eofGate,default,eofMessages.Enqueue,10))
        {
            await Until(()=>eofMessages.Any(message=>message.Contains("EndOfStreamException")));
            await Until(()=>eofMemory.Reads>=3);
            Check(await link.FileFallback&&!link.Completion.IsCompleted&&!eofMemory.Disposed&&ClipboardFormats.Granted(eofGate).Files);
            link.Stop();await link.Completion.WaitAsync(TimeSpan.FromSeconds(2));
            Check(eofMemory.Disposed&&!ClipboardFormats.Granted(eofGate).Files);
        }
        foreach (bool prefix in new[] { false, true })
        {
            using var stalledFrame = new IdleStream(prefix);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await ClipboardContentWire.Read(stalledFrame, deadline.Token, TimeSpan.FromMilliseconds(100));
                throw new InvalidOperationException("Stalled clipboard frame did not time out");
            }
            catch (IOException) { Check(elapsed.Elapsed < TimeSpan.FromSeconds(2)); }
        }
        await CheckRecovery(Check);
        await CheckRecoveryStopsAfterAuthenticationFailure(Check);
        await CheckTextReceipts(Check);
        await CheckLateTextReceipts(Check);
        await CheckDelayedImages(Check);
        var ticket=new SessionTicket(DateTimeOffset.UtcNow+TimeSpan.FromSeconds(1));
        var offer=new Packet(ClipboardRecoveryProtocol.OfferKind,1,Text:ticket.Value);
        Check(ClipboardRecoveryProtocol.IsOffer(offer,0)&&!ClipboardRecoveryProtocol.IsOffer(offer,1));
        Check(!ClipboardRecoveryProtocol.IsOffer(offer with{Data=[1]},0));
        var binding=new Packet(ClipboardRecoveryProtocol.BindKind,offer.Sequence,Text:offer.Text);
        Check(ClipboardRecoveryProtocol.IsBinding(binding,1)&&!ClipboardRecoveryProtocol.IsBinding(binding,2));
        Check(ticket.Consume(binding.Text,DateTimeOffset.UtcNow)&&!ticket.Consume(binding.Text,DateTimeOffset.UtcNow));
        Check(!new SessionTicket(DateTimeOffset.MinValue).Consume(binding.Text,DateTimeOffset.UtcNow));
        Console.WriteLine($"PASS {count} rich clipboard content/PNG CRC/no product text-image caps/CF_HTML byte offsets/framing/state/permission/busy/revoke contracts; TCP recovery with memory providers; no Windows clipboard");return count;
    }
}
