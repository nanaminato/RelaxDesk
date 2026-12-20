using System.Buffers.Binary;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transfers;

internal static class FileProtocolChecks
{
    public static async Task<int> Run()
    {
        int count = 0;
        void Check(bool condition) { if (!condition) throw new InvalidDataException($"File protocol assertion {count + 1}"); count++; }
        void Reject(Action action) { try { action(); throw new Exception("Invalid file operation accepted"); } catch (InvalidDataException) { count++; } }
        foreach (string path in new[] { "../x", "..\\x", "C:\\x", "\\\\server\\x", "/root", "a//b", "a/./b", "a/../b", "a:stream", "a\0b", "CON", "con.txt", "COM1.log", "LPT².txt", "NUL", "file.", "file ", ".relaxdesk-internal", "a?b", "a|b", new string('a', 256) }) Reject(() => TransferPaths.Relative(path));
        Check(TransferPaths.Relative("中文\\日本語/file.txt") == "中文/日本語/file.txt");
        Check(TransferPaths.Relative("", true) == ""); Reject(() => TransferPaths.Relative(""));
        foreach (long rate in new long[] { -1, 1, 65535, 1024L * 1024 * 1024 + 1 })
        {
            try { _ = new FileTransferClient(Stream.Null, default, rate); throw new Exception("Invalid rate accepted"); }
            catch (ArgumentOutOfRangeException) { count++; }
        }
        await using (var paced = new FileTransferClient(Stream.Null, default, 20 * 1024 * 1024))
        {
            Check(paced.EffectiveRateLimitBytesPerSecond == 20 * 1024 * 1024);
            Check(FileTransferClient.LinkRateForVideoBitrate(128_000) == 4_000);
            Check(FileTransferClient.LinkRateForVideoBitrate(512_000) == 16_000);
            Check(FileTransferClient.LinkRateForVideoBitrate(8_000_000) == 250_000);
            paced.SetLinkRateCeiling(FileTransferClient.LinkRateForVideoBitrate(512_000));
            Check(paced.EffectiveRateLimitBytesPerSecond == 16_000);
            foreach (int bitrate in new[] { 100_000, 128_000, 256_000, 512_000, 800_000, 1_000_000, 4_000_000 })
            {
                long budget = FileTransferClient.LinkRateForVideoBitrate(bitrate);
                Check(budget > 0 && budget * 32 <= bitrate);
                paced.SetLinkRateCeiling(budget);
                Check(paced.EffectiveRateLimitBytesPerSecond == budget);
            }
            paced.SetLinkRateCeiling(1);
            Check(paced.EffectiveRateLimitBytesPerSecond == 1);
            paced.SetLinkRateCeiling(30 * 1024 * 1024);
            Check(paced.EffectiveRateLimitBytesPerSecond == 20 * 1024 * 1024);
            paced.SetLinkRateCeiling(0);
            Check(paced.EffectiveRateLimitBytesPerSecond == 20 * 1024 * 1024);
            foreach (long badCeiling in new long[] { -1, FileTransferClient.MaximumRateBytesPerSecond + 1 })
            {
                try { paced.SetLinkRateCeiling(badCeiling); throw new Exception("Invalid link rate ceiling accepted"); }
                catch (ArgumentOutOfRangeException) { count++; }
            }
        }
        using (var inner = new MemoryStream())
        using (var accounting = new TrafficAccountingStream(inner, leaveOpen: true))
        {
            await accounting.WriteAsync(new byte[] { 1, 2, 3, 4 });
            accounting.Write([5, 6]);
            inner.Position = 0;
            byte[] readBuf = new byte[3];
            Check(await accounting.ReadAsync(readBuf) == 3 && accounting.Read(readBuf.AsSpan()) == 3);
            Check(accounting.Snapshot() == new ChannelTrafficSnapshot(6, 6) && accounting.Snapshot().TotalBytes == 12);
            Check(new SessionTrafficSnapshot(new(1, 2), 3, new(4, 5), new(6, 7), new(8, 9)).Report() ==
                  "control_rx_bytes=1 control_tx_bytes=2 video_rx_bytes=3 file_channel_rx_bytes=4 file_channel_tx_bytes=5 clipboard_rx_bytes=6 clipboard_tx_bytes=7 audio_channel_rx_bytes=8 audio_channel_tx_bytes=9");
        }
        foreach (bool createDirectory in new[] { false, true })
        {
            await using var disconnected = new FileTransferClient(Stream.Null, default);
            int interruptions = 0;
            disconnected.TransportInterrupted += _ => interruptions++;
            try
            {
                if (createDirectory) await disconnected.CreateDirectory("folder", default);
                else await disconnected.List("", 0, default);
                throw new InvalidOperationException("File channel EOF was accepted");
            }
            catch (IOException) { Check(!disconnected.Active && interruptions == 1); }
        }
        long large = 4L * 1024 * 1024 * 1024 + 17;
        TransferLimits.ValidateChunk(large + 100, large, large, 100); count++;
        Reject(() => TransferLimits.ValidateChunk(large + 100, large, large, 101));
        Reject(() => TransferLimits.ValidateChunk(large + 100, large, large - 1, 100));
        Reject(() => TransferLimits.ValidateChunk(large, large, large, 1));
        Reject(() => TransferLimits.ValidateChunk(-1, 0, 0, 1));
        Reject(() => TransferLimits.ValidateChunk(TransferLimits.MaximumFileBytes + 1, 0, 0, 1));
        string id = Guid.NewGuid().ToString("N");
        string credential = new('D', 64);
        var open = new TransferMessage("upload-open", id, 1, "mobile.bin", Length: large, Hash: new string('B', 64), ResumeToken: credential);
        foreach (var operation in new[] { open, new("suspend", id, 2),
            new("upload-status", id, 3, ResumeToken: credential), new("upload-cancel", id, 4, ResumeToken: credential) })
        {
            using var wire = new MemoryStream();
            await FileDataProtocol.Write(wire, operation, default);
            wire.Position = 0;
            Check(await FileDataProtocol.Read(wire, default) == operation);
            Check(!operation.ToString().Contains(credential));
        }
        Reject(() => FileDataProtocol.Validate(open with { ResumeToken = null }));
        Reject(() => FileDataProtocol.Validate(open with { ResumeToken = new string('x', 64) }));
        Reject(() => FileDataProtocol.Validate(open with { Hash = null }));
        Reject(() => FileDataProtocol.Validate(open with { Path = "folder/file" }));
        Reject(() => FileDataProtocol.Validate(open with { Overwrite = true }));
        Reject(() => FileDataProtocol.Validate(open with { Offset = large }));
        Reject(() => FileDataProtocol.Validate(new("upload-cancel", id, 1)));
        Reject(() => FileDataProtocol.Validate(new("suspend", id, 1, ResumeToken: credential)));
        foreach (var message in new[] { new TransferMessage("upload", id, 1, "目录/file", Length: large), new("download",id,1,"目录/file"),new("list",id,1,""),new("mkdir",id,1,"empty"),new("chunk",id,1,Offset:large,Data:[1]),new("complete",id,1,Hash:new string('A',64)),new("result",id,1,Error:"exists"),new("entries",id,1,Entries:[new("目录/file",false,large)]),new("ready",id,1,Length:large),new("progress",id,1,Offset:large),new("cancel",id,1),new("ping",id,1),new("pong",id,1) })
        {
            using var bytes=new MemoryStream();await FileDataProtocol.Write(bytes,message,default);bytes.Position=0;
            var read=await FileDataProtocol.Read(bytes,default);Check(read.Kind==message.Kind&&read.Offset==message.Offset&&read.Length==message.Length&&read.Path==message.Path);
        }
        var valid=new TransferMessage("chunk",id,1,Offset:large,Data:[1]);
        using (var encoded = new MemoryStream())
        {
            var full = valid with { Data = new byte[TransferLimits.ChunkBytes] };
            Random.Shared.NextBytes(full.Data!);
            await FileDataProtocol.Write(encoded, full, default);
            Check(encoded.Length == 4 + FileDataProtocol.ChunkHeaderBytes + TransferLimits.ChunkBytes);
            encoded.Position = 0;
            var decoded = await FileDataProtocol.Read(encoded, default);
            Check(decoded.Id == id && decoded.Sequence == 1 && decoded.Offset == large &&
                decoded.Data!.SequenceEqual(full.Data!));
            var bad = encoded.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(bad, FileDataProtocol.ChunkHeaderBytes);
            try { await FileDataProtocol.Read(new MemoryStream(bad), default); Check(false); }
            catch (InvalidDataException) { count++; }
        }
        var window = new FileTransferWindow();
        for (int i = 1; i <= 8; i++) window.Sent(i * 100, false);
        Check(window.Full);
        window.Confirm(new("progress", id, Offset: 400));
        Check(!window.Full && window.Pending);
        window.Sent(810, true);
        window.Confirm(new("progress", id, Offset: 800));
        window.Confirm(new("progress", id, Offset: 810));
        Check(!window.Pending);
        Reject(() => window.Confirm(new("progress", id, Offset: 810)));
        window.Sent(900, true);
        Reject(() => window.Confirm(new("progress", id, Offset: 899)));
        var link = new FileLinkBudget();
        Check(link.Reset(500_000) == 500_000);
        Check(link.Observe(10, 0, 1) == 500_000);
        Check(link.Observe(12, 0, 2) == 1_000_000);
        Check(link.Observe(120, 0, 3) == 500_000);
        Check(TransferPaths.SanitizeFileName("photo.jpg") == "photo.jpg");
        Check(TransferPaths.SanitizeFileName("folder/sub\\a:b*c?.txt ") == "a_b_c_.txt");
        Check(TransferPaths.SanitizeFileName("CON.txt") == "_CON.txt");
        Check(TransferPaths.SanitizeFileName(".relaxdesk-tmp") == "_.relaxdesk-tmp");
        Check(TransferPaths.SanitizeFileName("...", "fallback.bin") == "fallback.bin");
        Check(TransferPaths.SanitizeFileName(null, "fallback.bin") == "fallback.bin");
        Check(link.Observe(10, 1, 4) == 250_000);
        Check(link.Observe(10, 1, 4) == 500_000);
        string resumeToken=new string('A',64),prefix=new string('B',64);
        foreach(var resumeMessage in new[]{new TransferMessage("upload",id,1,"scope/file",Length:large,Resumable:true,ResumeToken:resumeToken),new("download",id,1,"scope/file",Offset:large,Resumable:true,ResumeToken:resumeToken,Hash:prefix),new("ready",id,1,Length:large,Offset:large,ResumeToken:resumeToken,Hash:prefix,Completed:true),new("committed",id,1),new("forget",id,1,ResumeToken:resumeToken)})
        {using var wire=new MemoryStream();await FileDataProtocol.Write(wire,resumeMessage,default);wire.Position=0;var roundtrip=await FileDataProtocol.Read(wire,default);Check(roundtrip==resumeMessage&&!roundtrip.ToString().Contains(resumeToken)&&!roundtrip.ToString().Contains("scope/file"));}
        Reject(()=>FileDataProtocol.Validate(new("forget",id,1)));
        foreach(var invalidResume in new[]{new TransferMessage("upload",id,1,"file",Resumable:true,ResumeToken:"short"),new("upload",id,1,"file",ResumeToken:resumeToken),new("download",id,1,"file",Resumable:true,ResumeToken:resumeToken),new("ready",id,1,ResumeToken:resumeToken),new("ready",id,1,Length:1,Offset:2,ResumeToken:resumeToken,Hash:prefix),new("ready",id,1,Completed:true),new("ping",id,1,Resumable:true),new("chunk",id,1,Data:[1],ResumeToken:resumeToken),new("committed",id,1,Offset:1),new("upload",id,1,"file",Offset:1)})Reject(()=>FileDataProtocol.Validate(invalidResume));
        foreach(var invalid in new[]{valid with{Sequence=0},valid with{Id="bad"},valid with{Offset=-1},valid with{Data=[]},valid with{Data=new byte[TransferLimits.ChunkBytes+1]},valid with{Path="x"},valid with{Hash=new string('A',64)},valid with{Length=-1},valid with{Kind="unknown"},valid with{Entries=[]},valid with{Overwrite=true}})Reject(()=>FileDataProtocol.Validate(invalid));
        byte[] header=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(header,FileDataProtocol.EnvelopeLimit+1);
        try{await FileDataProtocol.Read(new MemoryStream(header),default);throw new Exception("Oversize file data accepted");}catch(InvalidDataException){count++;}
        var gate=new AccessGate();gate.Approve([SessionCapabilities.FileTransfer]);Check(gate.Allows(SessionCapabilities.FileTransfer)&&!gate.Allows(SessionCapabilities.ClipboardText));
        Check(!gate.AcceptControl(new("file-state-v2",1,Code:1)));Check(!gate.AcceptControl(new("file-state-v2",1,Features:[SessionCapabilities.ClipboardText])));
        Check(!gate.AcceptControl(new("file-state-v2",1,FileResume:true)));Check(!gate.AcceptControl(new("file-state-v2",1,FileScope:Guid.NewGuid().ToString("N"))));
        Check(!gate.AcceptControl(new("file-state-v2",1)));gate.RevokeFeature(SessionCapabilities.FileTransfer);Check(!gate.AcceptControl(new("file-state-v2",2)));
        Check(gate.Accept(new("input",3,Code:65)));gate.Revoke();Check(!gate.Allows(SessionCapabilities.FileTransfer));Check(!gate.AcceptControl(new("file-state-v2",4)));
        return count;
    }
}
