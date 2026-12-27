using RelaxDesk.Mobile.Media;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using System.IO.Compression;

if (args is ["--mobile-quic-loopback", var peer, var certificate, var privateKey, var avcFixture, .. var options] &&
    (options.Length == 0 || options is ["--legacy-statistics"]))
{
    bool expectStatistics = options.Length == 0;
    await MobileQuicLoopback.Run(peer, certificate, privateKey, avcFixture, expectStatistics);
    await MobileQuicLoopback.Run(peer, certificate, privateKey, avcFixture, expectStatistics, silentLoss: true);
    return;
}

if (args is ["--serve-probe", var syntheticAsset])
{
    await AndroidProbeFixtureHost.Run(syntheticAsset);
    return;
}
if (args is ["--serve-live-probe", var liveAsset])
{
    await AndroidProbeFixtureHost.Run(liveAsset, continuous: true);
    return;
}
if (args is ["--serve-recovery-probe", var recoveryAsset])
{
    await AndroidProbeFixtureHost.Run(recoveryAsset, continuous: true, recovery: true);
    return;
}

if (args is ["--qos-matrix" or "--qos-window"])
{
    await BandwidthMatrix.Run(windowed: args[0] == "--qos-window");
    return;
}
await BackgroundContracts.Run();
ConnectionQrChecks.Run();
SavedHostDocumentChecks.Run();
RelayServerDocumentChecks.Run();
await SessionMessageChecks.Run();
NetworkChangeProbeChecks.Run();
await ManualClipboardChecks.Run();
Console.WriteLine($"PASS {AndroidVideoRecoveryChecks.Run()} Android video recovery checks");
await LosslessTcpWriteChecks.Run();
await LosslessRgbTileChecks.Run();

int checks = 0;
void Check(bool pass, string message)
{
    if (!pass) throw new InvalidOperationException(message);
    checks++;
}
void Reject(Action work, string message)
{
    try { work(); }
    catch (InvalidDataException) { checks++; return; }
    throw new InvalidOperationException(message);
}

byte[] originalPixels = [0, 0, 255, 0, 255, 0, 0, 255];
byte[] decodedPixels = new byte[originalPixels.Length];
MediaFrame LosslessFrame(byte[] pixels)
{
    using var compressed = new MemoryStream();
    using (var zip = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        zip.Write(pixels);
    return new(MediaCodec.DeflateBgra, 1, 0, 2, 1, true, false, 0, 0, [], compressed.ToArray());
}
DeflateBgra.Decode(LosslessFrame(originalPixels), decodedPixels);
Check(originalPixels.SequenceEqual(decodedPixels), "RGB lossless preserves exact BGRA bytes");
Reject(() => DeflateBgra.Decode(LosslessFrame([..originalPixels, 1]), decodedPixels), "Oversized RGB lossless image accepted");
Reject(() => DeflateBgra.Decode(LosslessFrame(originalPixels), new byte[4]), "Wrong RGB target length accepted");
try
{
    DeflateBgra.Decode(LosslessFrame([0, 1, 2, 3]), decodedPixels);
    throw new InvalidOperationException("Short RGB lossless image accepted");
}
catch (EndOfStreamException) { checks++; }

byte[] bootstrap = [0,0,0,1,0x67,0x42,0,0,1,0x68,0xce,0,0,0,1,0x65,0x88];
byte[] delta = [0,0,1,0x41,0x9a];
Check(AvcAccessUnit.HasBootstrap(bootstrap), "SPS/PPS/IDR across mixed start-code lengths");
Check(AvcAccessUnit.TryGetCodecSpecificData(bootstrap, out var sps, out var pps) &&
      sps.SequenceEqual(new byte[]{0,0,0,1,0x67,0x42}) &&
      pps.SequenceEqual(new byte[]{0,0,0,1,0x68,0xce}), "CSD uses exact parameter sets with four-byte prefixes");
Check(!AvcAccessUnit.HasBootstrap([0x77, ..bootstrap]), "Junk preceding first start code");
Check(!AvcAccessUnit.HasBootstrap(delta), "Dependent slice cannot bootstrap");
Check(!AvcAccessUnit.HasBootstrap(bootstrap.AsSpan(0, bootstrap.Length - 1)), "Truncated IDR");
Check(!AvcAccessUnit.HasBootstrap([0,0,0,14,0x67,0x42,0x68,0x65]), "AVCC not accepted by Annex B gate");
Check(!AvcAccessUnit.HasBootstrap([0,0,1,0x65,0x88]), "IDR without parameter sets");
Check(!AvcAccessUnit.HasBootstrap([0,0,1,0xe7,0x42,0,0,1,0x68,0xce,0,0,1,0x65,0x88]), "Forbidden NAL bit");

MediaFrame Frame(long n, bool key = false) => new(MediaCodec.H264,n,0,640,360,key,false,0,0,[],key ? bootstrap : delta,1,1);
var gate = new AvcFrameGate();
Check(gate.Accept(Frame(1)) == FrameAction.Drop, "No decode before bootstrap");
Check(gate.Accept(Frame(2, true)) == FrameAction.Reconfigure, "First config");
Check(gate.Accept(Frame(3)) == FrameAction.Decode, "Continuous delta");
Check(gate.Accept(Frame(5)) == FrameAction.Drop, "Gap discards deltas");
Check(gate.Accept(Frame(6, true) with { Data = delta }) == FrameAction.Drop, "Mislabelled keyframe");
Check(gate.Accept(Frame(7, true)) == FrameAction.Reconfigure, "Gap recovery");
Check(gate.Accept(Frame(8) with { VideoGeneration = 2 }) == FrameAction.Drop, "Video change waits for bootstrap");
Check(gate.Accept(Frame(9, true) with { VideoGeneration = 2 }) == FrameAction.Reconfigure, "Video change config");
Check(gate.Accept(Frame(10) with { VideoGeneration = 2, DisplayGeneration = 2 }) == FrameAction.Drop, "Display change waits");
Check(gate.Accept(Frame(11, true) with { VideoGeneration = 2, DisplayGeneration = 2 }) == FrameAction.Reconfigure, "Display change config");
Reject(() => gate.Accept(Frame(11)), "Replay accepted");
Reject(() => gate.Accept(Frame(12)), "Old generation accepted");
Reject(() => gate.Accept(Frame(12) with { Codec = MediaCodec.DeflateBgra }), "Deflate accepted");
Check(gate.Accept(Frame(12, true) with { VideoGeneration = 2, DisplayGeneration = 2, Width = 800 }) == FrameAction.Reconfigure, "Size change config");

byte[] hevcParameterSets = [0,0,0,1,0x40,1,0x80,0,0,0,1,0x42,1,0x80,0,0,0,1,0x44,1,0x80];
byte[] hevcBootstrap = [..hevcParameterSets,0,0,1,0x26,1,0x80];
byte[] hevcDelta = [0,0,1,2,1,0x80];
Check(HevcAccessUnit.TryGetCodecSpecificData(hevcBootstrap, out byte[] hevcCsd) &&
      hevcCsd.SequenceEqual(hevcParameterSets), "HEVC configuration concatenates VPS/SPS/PPS");
Check(!HevcAccessUnit.HasBootstrap(hevcBootstrap.AsSpan(4)), "HEVC configuration requires VPS");
Check(!HevcAccessUnit.HasBootstrap([..hevcParameterSets, ..hevcDelta]), "HEVC delta cannot bootstrap");
Check(!HevcAccessUnit.HasBootstrap([..hevcParameterSets, 0,0,1,0x26,0,0x80]), "Invalid HEVC temporal ID");
MediaFrame Hevc(long n, bool key = false) => Frame(n, key) with
{
    Codec = MediaCodec.Hevc, HardwareEncoded = true, Data = key ? hevcBootstrap : hevcDelta
};
Reject(() => new AvcFrameGate().Accept(Hevc(1, true)), "Unnegotiated HEVC accepted");
var hevcGate = new AvcFrameGate(allowHevc: true);
Check(hevcGate.Accept(Hevc(1, true)) == FrameAction.Reconfigure, "Negotiated HEVC starts from a random access frame");
Check(hevcGate.Accept(Hevc(2)) == FrameAction.Decode, "Continuous HEVC decode");
Check(hevcGate.Accept(Frame(3)) == FrameAction.Drop, "Fallback waits for an H.264 keyframe");
Check(hevcGate.Accept(Frame(4, true)) == FrameAction.Reconfigure, "Fallback reconfigures as H.264");
var hdrGate = new AvcFrameGate(allowHevc: true);
Check(hdrGate.Accept(Hevc(1, true) with { HevcHdr = true }) == FrameAction.Reconfigure, "HDR bootstrap");
Check(hdrGate.Accept(Hevc(2)) == FrameAction.Drop, "SDR transition requires fresh parameter sets");
Check(hdrGate.Accept(Hevc(3, true)) == FrameAction.Reconfigure, "SDR keyframe rebuilds the Main10 decoder");
Check(hdrGate.Accept(Hevc(4) with { HevcHdr = true }) == FrameAction.Drop, "Reject HDR delta after SDR");
var hdrQueue = new BoundedAvcQueue(allowHevc: true, allowHdr: true,
    onKeyFrameNeeded: () => throw new Exception("HDR withdrawal already requests its own keyframe"));
Check(hdrQueue.TryEnqueue(Hevc(1, true) with { HevcHdr = true }, out _), "Queue negotiated HDR");
Check(hdrQueue.TryDequeue(out var hdrWork), "HDR ready for decode");
Check(hdrQueue.TryEnqueue(Hevc(2) with { HevcHdr = true }, out _), "Pending HDR delta");
Check(hdrQueue.TryRejectHdr() && !hdrQueue.TryRejectHdr(), "Only one HDR withdrawal per session");
Check(!hdrQueue.IsCurrent(hdrWork) && hdrQueue.Depth == 0 && hdrQueue.WaitingForBootstrap,
    "Switching to SDR invalidates old HDR work");
Check(!hdrQueue.TryEnqueue(Hevc(3, true) with { HevcHdr = true }, out _), "In-flight HDR keyframe ignored");
Check(hdrQueue.TryEnqueue(Hevc(4, true), out _), "SDR keyframe accepted after withdrawal");
Check(hdrQueue.TryDequeue(out var sdrWork) &&
      sdrWork.Action == FrameAction.Reconfigure && !sdrWork.Frame.HevcHdr, "SDR HEVC remains available");
Check(!hdrQueue.TryRejectHdr() && hdrQueue.IsCurrent(sdrWork), "Late fallback cannot discard the SDR bootstrap");
var hevcQueue = new BoundedAvcQueue(allowHevc: true);
Check(!hevcQueue.TryRejectHdr() && !hevcQueue.TryEnqueue(Hevc(1, true) with { HevcHdr = true }, out _),
    "Forced SDR and legacy sessions never withdraw or accept HDR");
Check(hevcQueue.TryEnqueue(Hevc(1, true), out _), "Queue negotiates HEVC");
Check(hevcQueue.TryDequeue(out var firstHevc), "HEVC is queued for decoding");
hevcQueue.RejectHevc();
Check(!hevcQueue.IsCurrent(firstHevc), "Rejecting HEVC invalidates queued decode work");
Check(!hevcQueue.TryEnqueue(Hevc(2, true), out _), "Rejecting HEVC ignores in-flight HEVC");
Check(hevcQueue.TryEnqueue(Frame(3, true), out _) && hevcQueue.TryDequeue(out var fallback) &&
      fallback.Action == FrameAction.Reconfigure, "H.264 bootstrap survives HEVC rejection");

MediaFrame Av1(long n, bool key = false) => Frame(n, key) with
{
    Codec = MediaCodec.Av1, HardwareEncoded = true, Data = [0x12, 0x00, 0x0A, 0x0A]
};
Reject(() => new AvcFrameGate().Accept(Av1(1, true)), "Unnegotiated AV1 accepted");
var av1Gate = new AvcFrameGate(allowHevc: true, allowAv1: true);
foreach (var make in new Func<long, bool, MediaFrame>[] { Frame, Hevc, Av1 })
{
    var queue = new BoundedAvcQueue(allowHevc: true, allowAv1: true);
    Check(queue.TryEnqueue(make(1, true), out _) && queue.TryDequeue(out _), "Bootstrap before loss");
    Check(!queue.TryEnqueue(make(3, false), out _) && !queue.TryEnqueue(make(4, false), out _) &&
        !queue.TryDequeue(out _), "No dependent samples reach MediaCodec after a network gap");
    Check(queue.TryEnqueue(make(5, true), out _) && queue.TryDequeue(out var resumed) &&
        resumed.Action == FrameAction.Reconfigure, "Independent frame restores decoding after loss");
}
Check(av1Gate.Accept(Av1(1, true)) == FrameAction.Reconfigure, "Negotiated AV1 starts from keyframe");
Check(av1Gate.Accept(Av1(2)) == FrameAction.Decode, "Continuous AV1 decode");
Check(av1Gate.Accept(Hevc(3, true)) == FrameAction.Reconfigure, "AV1 fallback reconfigures as HEVC");
var av1Queue = new BoundedAvcQueue(allowHevc: true, allowAv1: true);
Check(av1Queue.TryEnqueue(Av1(1, true), out _), "Queue negotiates AV1");
Check(av1Queue.TryDequeue(out var firstAv1), "AV1 is queued for decoding");
av1Queue.RejectAv1();
Check(!av1Queue.IsCurrent(firstAv1), "Rejecting AV1 invalidates queued decode work");
Check(!av1Queue.TryEnqueue(Av1(2, true), out _), "Rejecting AV1 ignores in-flight AV1");
Check(av1Queue.TryEnqueue(Hevc(3, true), out _) && av1Queue.TryDequeue(out var av1Fallback) &&
      av1Fallback.Action == FrameAction.Reconfigure, "HEVC bootstrap survives AV1 rejection");

using var stream = new MemoryStream();
await MediaProtocol.Write(stream, Frame(1, true));
await MediaProtocol.Write(stream, Frame(2));
stream.Position = 0;
var wireGate = new AvcFrameGate();
var channel = new TcpTlsVideoChannel(stream, true, true);
Check(wireGate.Accept(await channel.Read(default)) == FrameAction.Reconfigure, "Core wire -> bootstrap");
Check(wireGate.Accept(await channel.Read(default)) == FrameAction.Decode, "Core wire -> delta");
Check(stream.Position == stream.Length, "Exact frame boundaries");

if (args is not ([] or [_] or [_, "--idle"]))
    throw new ArgumentException("Usage: RelaxDesk.Android.Tests [probe.rdm2 [--idle]] | --serve-probe probe.rdm2");
if (args is [var file, ..])
{
    using var fixture = File.OpenRead(file);
    var reader = new TcpTlsVideoChannel(fixture, true, true);
    var fixtureGate = new AvcFrameGate();
    int count = 0;
    while (fixture.Position < fixture.Length)
    {
        var action = fixtureGate.Accept(await reader.Read(default));
        Check(action == (count == 0 ? FrameAction.Reconfigure : FrameAction.Decode), "Generated fixture GOP");
        count++;
    }
    Check(count == 48, "Generated fixture frame count");
}
Console.WriteLine($"Android media contracts: {checks}");
Console.WriteLine($"Android device proof contracts: {DeviceProofTests.Run()}");
Console.WriteLine($"Android pipeline & viewport contracts: {RelaxDesk.Android.Tests.PipelineAndViewportTests.Run()}");
Console.WriteLine($"Android display lifecycle contracts: {AndroidDisplaySessionTests.Run()}");
Console.WriteLine($"Android certificate trust contracts: {await ServerTrustConfirmationTests.Run()}");
Console.WriteLine($"Android session termination contracts: {await SessionTerminationTests.Run()}");
if (args is [var fixturePath, ..])
    Console.WriteLine($"Android pinned TLS loopback contracts: {await SessionLoopbackTests.Run(fixturePath, includeIdle: args.Length == 2)}");

Console.WriteLine($"Android video settings contracts: {AndroidVideoSettingsTests.Run()}");

Console.WriteLine($"Android burst/expiry/diagnostics contracts: {await AndroidQueueBurstTests.Run()}");
Console.WriteLine($"Android external input contracts: {RelaxDesk.Android.Tests.ExternalInputTests.Run()}");
Console.WriteLine($"Android keyboard input engine contracts: {RelaxDesk.Android.Tests.KeyboardInputEngineTests.Run()}");
Console.WriteLine($"Android audio watermark contracts: {RelaxDesk.Android.Tests.AudioPlaybackWatermarkTests.Run()}");
Console.WriteLine($"Android keyboard layout contracts: {RelaxDesk.Android.Tests.KeyboardLayoutMetricsTests.Run()}");
