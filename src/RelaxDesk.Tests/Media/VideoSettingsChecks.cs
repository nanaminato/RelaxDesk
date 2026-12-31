using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Media;

internal static class VideoSettingsChecks
{
    private sealed class Clock:TimeProvider{
        private long _value;public override long TimestampFrequency=>1000;public override long GetTimestamp()=>_value;public void Advance(int ms)=>_value+=ms;}
    internal static async Task<int> Run()
    {
        int count=0;void Check(bool value){if(!value)throw new Exception("Video settings contract");count++;}
        void Reject(Action action){bool failed=false;try{action();}catch(Exception e)when(e is InvalidDataException or InvalidOperationException or ArgumentOutOfRangeException){failed=true;}Check(failed);}
        var pause = VideoPauseProtocol.Change(1, paused: true);
        var resumeDisplay = VideoPauseProtocol.Change(2, paused: false, "display-2", 1);
        Check(VideoPauseProtocol.ValidRequest(pause) && VideoPauseProtocol.ValidRequest(resumeDisplay));
        Check(!VideoPauseProtocol.ValidRequest(pause with { Sequence = 0 }));
        Check(!VideoPauseProtocol.ValidRequest(pause with { Text = "unexpected" }));
        Check(!VideoPauseProtocol.ValidRequest(resumeDisplay with { DisplayGeneration = 0 }));
        Check(!VideoPauseProtocol.ValidRequest(resumeDisplay with { DisplayId = null }));
        var pauseAck = VideoPauseProtocol.Response(pause);
        using var pauseBytes = new MemoryStream();
        await Wire.Write(pauseBytes, pauseAck);
        pauseBytes.Position = 0;
        Check(await Wire.Read(pauseBytes) == pauseAck && VideoPauseProtocol.ValidResponse(pauseAck));
        Check(!VideoPauseProtocol.ValidResponse(pause));
        string validHash = new string('a', 64);
        var wpReq = WallpaperThumbnailProtocol.Request(1, validHash);
        var wpReqEmpty = WallpaperThumbnailProtocol.Request(2);
        Check(WallpaperThumbnailProtocol.ValidRequest(wpReq) && WallpaperThumbnailProtocol.ValidRequest(wpReqEmpty));
        Check(!WallpaperThumbnailProtocol.ValidRequest(wpReq with { Sequence = 0 }));
        Check(!WallpaperThumbnailProtocol.ValidRequest(wpReq with { Text = "not-a-sha256" }));
        byte[] fakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
        var wpResp = WallpaperThumbnailProtocol.Response(1, 480, 270, fakeJpeg, validHash);
        var wpUnchanged = WallpaperThumbnailProtocol.Response(1, 0, 0, null, validHash);
        var wpUnavailable = WallpaperThumbnailProtocol.Response(1, 0, 0, null, null);
        Check(WallpaperThumbnailProtocol.ValidResponse(wpResp) && WallpaperThumbnailProtocol.ValidResponse(wpUnchanged) && WallpaperThumbnailProtocol.ValidResponse(wpUnavailable));
        Check(!WallpaperThumbnailProtocol.ValidResponse(wpResp with { Data = [0x00, 0x01, 0x02, 0x03] }));
        Check(!WallpaperThumbnailProtocol.ValidResponse(wpResp with { Width = WallpaperThumbnailProtocol.MaxWidth + 1 }));
        Check(!WallpaperThumbnailProtocol.ValidResponse(wpResp with { Text = null }));
        using var wpBytes = new MemoryStream();
        await Wire.Write(wpBytes, wpResp);
        wpBytes.Position = 0;
        var wpRead = await Wire.Read(wpBytes);
        Check(wpRead.Kind == wpResp.Kind && wpRead.Width == 480 && wpRead.Height == 270 && wpRead.Text == validHash && wpRead.Data!.SequenceEqual(fakeJpeg));
        var initial=VideoSettingsProtocol.Default;
        var sender = new QuicSendStatistics(100, 2, RttMicroseconds: 62_500);
        Check(sender.IsValid && !(sender with { RttMicroseconds = 0 }).IsValid);
        var queue = new VideoQueueStatistics(2, 0, 3_000);
        Check(queue.IsValid && !(queue with { BackpressureMilliseconds = -1 }).IsValid);
        var senderPong = new Packet("pong-v2", 1, QuicSend: sender, VideoQueue: queue);
        using var senderBytes = new MemoryStream();
        await Wire.Write(senderBytes, senderPong);
        senderBytes.Position = 0;
        Check(await Wire.Read(senderBytes) == senderPong);
        var softwareRate = new SoftwareEncodeRate();
        for (int i = 0; i < 7; i++) Check(!softwareRate.Observe(60));
        Check(!softwareRate.Observe(double.NaN) && softwareRate.Limit == 144);
        Check(softwareRate.Observe(60) && softwareRate.Limit == 14);
        for (int i = 0; i < 8; i++) softwareRate.Observe(10);
        Check(softwareRate.Limit == 17);
        for (int i = 0; i < 8; i++) softwareRate.Observe(1000);
        Check(softwareRate.Limit == 5);
        softwareRate.Reset();
        Check(softwareRate.Limit == 144);
        var encoder = new VideoEncoderStatus(MediaCodec.H264, false, "Software MFT", 1280, 720, 1,
            30, 8_000_000, EncoderRateMode.ConstantBitrate, 90, EncoderFallbackReason.HardwareFailed);
        var encoderPacket = new Packet(VideoEncoderStatusProtocol.Kind, 8, EncoderStatus: encoder);
        Check(VideoEncoderStatusProtocol.Valid(encoderPacket));
        using var encoderBytes = new MemoryStream();
        await Wire.Write(encoderBytes, encoderPacket);
        Check(!System.Text.Encoding.UTF8.GetString(encoderBytes.ToArray(), sizeof(int), (int)encoderBytes.Length - sizeof(int))
            .Contains("captureWidth", StringComparison.OrdinalIgnoreCase));
        encoderBytes.SetLength(0);
        var capturePacket = encoderPacket with { EncoderStatus = encoder with { CaptureWidth = 2560, CaptureHeight = 1440 } };
        Check(VideoEncoderStatusProtocol.Valid(capturePacket));
        await Wire.Write(encoderBytes, capturePacket);
        encoderBytes.Position = 0;
        Check(await Wire.Read(encoderBytes) == capturePacket);
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { CaptureWidth = 2560 } }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { CaptureWidth = 7680, CaptureHeight = 4320 } }));
        Check(VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { SoftwarePacingLimited = true } }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { Hardware = true, SoftwarePacingLimited = true } }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { Sequence = 0 }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { Name = "wrong\nname" } }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { Codec = MediaCodec.H264444 } }));
        var hevc444Status = encoder with { Codec = MediaCodec.Hevc444, Hardware = true, Name = "hevc_nvenc 4:4:4 (in-process)" };
        Check(VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = hevc444Status }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = hevc444Status with { Policy = EncoderPolicyApplied.StandardChroma } }));
        Check(MediaProtocol.IsHighChromaVideo(MediaCodec.H264444) && MediaProtocol.IsHighChromaVideo(MediaCodec.Hevc444));
        Check(!MediaProtocol.IsHighChromaVideo(MediaCodec.Hevc));
        var policyStatus = encoder with { Policy = EncoderPolicyApplied.SoftwareOnly | EncoderPolicyApplied.StandardChroma };
        Check(VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = policyStatus }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = policyStatus with { Hardware = true } }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = policyStatus with { Policy = (EncoderPolicyApplied)4 } }));
        Check(!VideoSettingsProtocol.Empty(encoderPacket));
        Check(new VideoProfile(VideoEncoderPreference.SoftwareOnly, 10).IsValid);
        Check(!new VideoProfile(RateControl: (VideoRateControlPreference)4).IsValid);
        Check(new VideoProfile(RateControl: VideoRateControlPreference.ConstantQuality, QualityQp: 28).IsValid);
        Check(!new VideoProfile(QualityQp: 28).IsValid && !new VideoProfile(
            RateControl: VideoRateControlPreference.ConstantQuality, QualityQp: 52).IsValid);
        var budgetClock = new Clock();
        var qualityBudget = new QualityVideoBudget(budgetClock);
        Check(qualityBudget.TryAdmit(125_000, 1_000_000));
        Check(!qualityBudget.TryAdmit(1, 1_000_000));
        budgetClock.Advance(500);
        Check(!qualityBudget.TryAdmit(31_251, 500_000));
        Check(qualityBudget.TryAdmit(31_250, 500_000));
        budgetClock.Advance(5_000);
        Check(!qualityBudget.TryAdmit(62_501, 500_000));
        Check(qualityBudget.TryAdmit(62_500, 500_000));
        Check(new VideoProfile(GopSeconds: 120, QsvIntraRefresh: true).IsValid);
        Check(!new VideoProfile(GopSeconds: 121).IsValid);
        Check(!new VideoProfile(GopSeconds: 11).IsValid && !new VideoProfile(GopSeconds: -1).IsValid);
        Check(VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { GopFrames = 1440, GopAdjusted = true } }));
        Check(!VideoEncoderStatusProtocol.Valid(encoderPacket with { EncoderStatus = encoder with { GopFrames = 17281 } }));
        Check(!new VideoProfile((VideoEncoderPreference)(-1)).IsValid);
        var profileOffer = new Packet(FullControlProtocol.Request, VideoProfile: new(VideoEncoderPreference.HardwarePreferred, 2, VideoRateControlPreference.ConstrainedVariableBitrate));
        using var profileBytes = new MemoryStream();
        await Wire.Write(profileBytes, profileOffer);
        profileBytes.Position = 0;
        Check(await Wire.Read(profileBytes) == profileOffer && !VideoSettingsProtocol.Empty(profileOffer));
        var policy = new VideoPolicy(20, 3_000_000, 1080).Validate();
        const VideoPolicyLimits allLimits = VideoPolicyLimits.FrameRate | VideoPolicyLimits.Bitrate | VideoPolicyLimits.Resolution;
        Check(policy.Apply(initial) == (new VideoSettings(20, 3_000_000, 1, 1080), allLimits));
        Check(policy.Apply(new(15, 2_000_000, 1, 720)) == (new VideoSettings(15, 2_000_000, 1, 720), VideoPolicyLimits.None));
        Reject(() => new VideoPolicy(MaximumHeight: 900).Validate());
        Reject(() => new VideoPolicy(MaximumFramesPerSecond: 0).Validate());
        Check(!VideoPolicy.ValidLimits((VideoPolicyLimits)8, initial));
        Check(!VideoPolicy.ValidLimits(VideoPolicyLimits.Resolution, initial));
        Check(VideoSettingsProtocol.EncodedSize(3840,2160,1080)==(1920,1080));
        Check(VideoSettingsProtocol.EncodedSize(2160,3840,720)==(720,1280));
        Check(VideoSettingsProtocol.EncodedSize(3440,1440,1080)==(1920,802));
        Check(VideoSettingsProtocol.EncodedSize(1280,720,2160)==(1280,720));
        byte[] sourcePixels = Enumerable.Range(0, 4 * 4 * 4).Select(value => (byte)value).ToArray();
        byte[] scaledPixels = new byte[2 * 2 * 4];
        BgraDownsampling.ResizeInto(sourcePixels, 4, 4, scaledPixels, 2, 2);
        Check(scaledPixels.AsSpan().SequenceEqual(new byte[] { 10, 11, 12, 255, 18, 19, 20, 255, 42, 43, 44, 255, 50, 51, 52, 255 }));
        Array.Fill(sourcePixels, (byte)33);
        BgraDownsampling.ResizeInto(sourcePixels, 4, 4, scaledPixels, 2, 2);
        Check(scaledPixels.AsSpan().SequenceEqual(BgraDownsampling.Resize(sourcePixels, 4, 4, 2, 2)) && scaledPixels[0] == 33);
        Reject(() => BgraDownsampling.ResizeInto(sourcePixels, 4, 4, sourcePixels.AsSpan(0, 16), 2, 2));
        Reject(()=>VideoSettingsProtocol.Validate(initial with { MaximumHeight = 900 }));
        var scaled = new Packet(VideoSettingsProtocol.RequestKind, 1, VideoVersion: VideoSettingsProtocol.Version, VideoSettings: initial with { MaximumHeight = 1080 });
        Check(!VideoSettingsProtocol.ValidCommand(scaled) && VideoSettingsProtocol.ValidCommand(scaled, allowScaling: true));
        var scalingGate = new AccessGate();
        scalingGate.Approve(inputVersion: InputProtocol.Version, displayVersion: DisplayProtocol.TopologyVersion,
            videoVersion: VideoSettingsProtocol.Version);
        Check(!scalingGate.AcceptControl(scaled));
        scalingGate.Approve(inputVersion: InputProtocol.Version, displayVersion: DisplayProtocol.TopologyVersion,
            videoVersion: VideoSettingsProtocol.Version, videoScaling: true);
        Check(scalingGate.AcceptControl(scaled));
        Reject(() => scalingGate.Approve(videoVersion: VideoSettingsProtocol.Version, videoScaling: true));
        foreach(int fps in new[]{0,4,145,int.MaxValue})Reject(()=>VideoSettingsProtocol.Validate(initial with{FramesPerSecond=fps}));
        foreach(int bitrate in new[]{0,99999,100000001,int.MaxValue})Reject(()=>VideoSettingsProtocol.Validate(initial with{Bitrate=bitrate}));
        foreach(int gen in new[]{0,-1,1000001})Reject(()=>VideoSettingsProtocol.Validate(initial with{Generation=gen}));
        Check(VideoSettingsProtocol.Validate(new(5,100_000,1)) is not null&&VideoSettingsProtocol.Validate(new(5,1_000_000,1)) is not null&&VideoSettingsProtocol.Validate(new(144,100_000_000,1_000_000)) is not null);
        var command=new Packet(VideoSettingsProtocol.RequestKind,1,VideoVersion:VideoSettingsProtocol.Version,VideoSettings:initial with{FramesPerSecond=15});var gate=new AccessGate();
        Check(!gate.AcceptControl(command));gate.Approve();Check(!gate.AcceptControl(command));gate.Approve(videoVersion:VideoSettingsProtocol.Version);Check(gate.AcceptControl(command));Check(!gate.AcceptControl(command));
        Check(!gate.AcceptControl(command with{Sequence=2,Text="extra"}));Check(!gate.AcceptControl(command with{Sequence=2,VideoVersion=VideoSettingsProtocol.Version-1}));Check(gate.AcceptControl(command with{Sequence=2}));
        Check(!gate.Accept(new("input",3,Code:65,VideoVersion:VideoSettingsProtocol.Version)));Check(!gate.AcceptControl(new("ping-v2",3,VideoSettings:initial)));gate.Revoke();Check(!gate.AcceptControl(command with{Sequence=3}));Reject(()=>gate.Approve(videoVersion:VideoSettingsProtocol.Version-1));
        var clock=new Clock();var host=new HostVideoSettings(clock);var viewer=new ViewerVideoSettings(initial,clock);
        MediaFrame Frame(int generation)=>new(MediaCodec.H264,1,0,1,1,true,false,0,0,[],[1],VideoGeneration:generation);
        Packet Request(VideoSettings value, long sequence) => new(VideoSettingsProtocol.RequestKind, sequence,
            VideoVersion: VideoSettingsProtocol.Version, VideoSettings: value);
        {
            var adviceClock = new Clock();
            var advisor = new NetworkRefreshAdvisor(adviceClock);
            ConnectionQualitySample Network(int t, int rtt = 300, int path = 0) =>
                new(t, rtt, 20 * t, 200_000 * t, 0, path);
            for (int i = 0; i <= 30; i++) advisor.Observe(Network(i) with { Frames = 0 }, 120);
            Check(advisor.Offer is null);
            for (int i = 31; i <= 41; i++) advisor.Observe(Network(i), 120);
            Check(advisor.Offer is null);
            advisor.Observe(Network(42, path: 1), 120);
            for (int i = 43; i <= 53; i++) advisor.Observe(Network(i, path: 1), 120);
            Check(advisor.Offer is null);
            advisor.Observe(Network(54, path: 1), 120);
            Check(advisor.Offer == NetworkRefresh.Weak);
            advisor.Dismiss();
            for (int i = 55; i < 143; i++) advisor.Observe(Network(i, 20, 1), 3);
            Check(advisor.Offer is null);
            advisor.Observe(Network(143, 20, 1), 3);
            Check(advisor.Offer == NetworkRefresh.Stable);
            adviceClock.Advance(21000);
            Check(advisor.Offer is null);
            var refreshHost = new HostVideoSettings(clock);
            var receiver = new ViewerVideoSettings(initial, clock);
            receiver.Presented(Frame(1));
            var weak = receiver.Request(initial.FramesPerSecond, initial.Bitrate, null, NetworkRefresh.Weak);
            Check(weak.GopSeconds(120) == 3 && !VideoSettingsProtocol.ValidInitialRequest(weak, true));
            Check(!VideoSettingsProtocol.ValidCommand(Request(weak with { Refresh = (NetworkRefresh)99 }, 1)));
            refreshHost.Request(Request(weak, 1));
            receiver.BindRequestSequence(1);
            var ack = refreshHost.Commit(refreshHost.Pending!);
            Reject(() => receiver.Receive(ack with { VideoSettings = ack.VideoSettings! with { Refresh = NetworkRefresh.Stable } }));
            receiver.Receive(ack);
            receiver.Presented(Frame(2));
            clock.Advance(1001);
            Check(receiver.Request(15, 2_000_000).Refresh == NetworkRefresh.Weak);
        }
        Reject(()=>viewer.Request(15,2_000_000));viewer.Presented(Frame(1));Check(viewer.Ready);
        var request=Request(viewer.Request(30,12_000_000), 7);
        viewer.BindRequestSequence(request.Sequence);
        host.Request(request);
        Check(host.Pending==new VideoSettings(30,12_000_000,2)&&host.Current==initial&&viewer.Pending);
        Reject(()=>host.Request(request));Reject(()=>viewer.Request(30,8_000_000));Reject(()=>host.Commit(initial));
        Check(!viewer.Accept(Frame(2)) && viewer.Accept(Frame(1)));
        viewer.Presented(Frame(2));
        Reject(() => host.Commit(host.Pending! with { Bitrate = 13_000_000 }));
        Reject(() => host.Commit(host.Pending! with { FramesPerSecond = 24 }));
        var state = host.Commit(host.Pending!);
        Reject(()=>viewer.Receive(state with { Sequence = 6 }));
        Reject(()=>viewer.Receive(state with { VideoSettings = state.VideoSettings! with { Generation = 3 } }));
        Reject(() => viewer.Receive(state with { VideoSettings = state.VideoSettings! with { FramesPerSecond = 31 } }));
        Reject(() => viewer.Receive(state with { VideoSettings = state.VideoSettings! with { Bitrate = 13_000_000 } }));
        Reject(() => viewer.Receive(state with
        {
            VideoSettings = state.VideoSettings! with { MaximumHeight = 720 }, VideoLimits = VideoPolicyLimits.Resolution
        }));
        Reject(() => viewer.Receive(state with { VideoLimits = VideoPolicyLimits.Bitrate }));
        Check(viewer.Current == initial && viewer.Pending && !viewer.Accept(Frame(2)));
        Check(viewer.Receive(state) && viewer.Pending && viewer.Current == new VideoSettings(30,12_000_000,2));
        Check(!viewer.Accept(Frame(1)) && viewer.Accept(Frame(2)));
        viewer.Presented(Frame(2));Check(!viewer.Pending&&!viewer.Ready&&viewer.Current==host.Current);
        Reject(()=>viewer.Receive(state));Reject(()=>host.Request(Request(host.Current with{FramesPerSecond=30}, 8)));
        clock.Advance(1000);Check(viewer.Ready);
        request=Request(viewer.Request(144,100_000_000), 8);
        viewer.BindRequestSequence(request.Sequence);host.Request(request);
        Check(!viewer.Receive(host.Commit(host.Pending!)) && viewer.Pending && !viewer.Accept(Frame(2)));
        viewer.Presented(Frame(3));Check(!viewer.Pending&&!viewer.Ready);clock.Advance(1000);Check(viewer.Ready);
        var policyHost = new HostVideoSettings(clock, policy);
        Check(policyHost.InitialLimits == allLimits);
        var policyViewer = new ViewerVideoSettings(policyHost.Current, clock, allLimits, allowScaling: true);
        policyViewer.Presented(Frame(1));
        Check(policyViewer.ApplyKnownHostLimits(initial) == policyViewer.Current);
        policyHost.Request(Request(policyViewer.Request(30, 8_000_000, null), 11));
        policyViewer.BindRequestSequence(11);
        Reject(() => policyHost.Commit(initial with { Generation = 2 }));
        var clamped = policyHost.Commit(policyHost.Pending!);
        Check(clamped is { Sequence: 11, VideoLimits: allLimits });
        Reject(() => policyViewer.Receive(clamped with { VideoLimits = allLimits & ~VideoPolicyLimits.Bitrate }));
        Check(!policyViewer.Receive(clamped) && policyViewer.Current == policyHost.Current && policyViewer.Limits == allLimits);
        policyViewer.Presented(Frame(2));
        Check(!policyViewer.Pending);
        clock.Advance(1000);
        policyHost.Request(Request(policyViewer.Request(15, 2_000_000, 720), 12));
        policyViewer.BindRequestSequence(12);
        policyViewer.Receive(policyHost.Commit(policyHost.Pending!));
        policyViewer.Presented(Frame(3));
        Check(policyViewer.Limits == VideoPolicyLimits.None);
        Check(policyViewer.ApplyKnownHostLimits(new(60, 12_000_000, 3, 2160)) == new VideoSettings(20, 3_000_000, 3, 1080));
        Check(policyViewer.ApplyKnownHostLimits(new(15, 2_500_000, 3, 720)) == new VideoSettings(15, 2_500_000, 3, 720));

        var admittedBelowLimit = new VideoSettings(15, 2_000_000, 1, 720);
        var learnedHost = new HostVideoSettings(clock, policy, admittedBelowLimit);
        var learnedViewer = new ViewerVideoSettings(learnedHost.Current, clock, learnedHost.InitialLimits, allowScaling: true);
        learnedViewer.Presented(Frame(1));
        var aboveLimit = learnedViewer.Request(60, 12_000_000, null);
        learnedViewer.BindRequestSequence(1);
        learnedHost.Request(Request(aboveLimit, 1));
        var learnedGrant = learnedHost.Commit(learnedHost.Pending!);
        Reject(() => learnedViewer.Receive(learnedGrant with { Sequence = 2 }));
        Check(learnedViewer.ApplyKnownHostLimits(aboveLimit) == aboveLimit);
        learnedViewer.Receive(learnedGrant);
        Check(learnedViewer.ApplyKnownHostLimits(aboveLimit) == policy.Apply(aboveLimit).Settings);
        var initialRequest = new VideoSettings(60, 12_000_000, 1, 2160);
        Check(VideoSettingsProtocol.ValidInitialRequest(initialRequest, allowScaling: true));
        Check(!VideoSettingsProtocol.ValidInitialRequest(initialRequest, allowScaling: false));
        Check(!VideoSettingsProtocol.ValidInitialRequest(initialRequest with { Generation = 2 }, allowScaling: true));
        var negotiatedHost = new HostVideoSettings(clock, policy, initialRequest);
        Check(negotiatedHost.Current == new VideoSettings(20, 3_000_000, 1, 1080) && negotiatedHost.InitialLimits == allLimits);
        Check(VideoPolicy.ValidGrant(initialRequest, negotiatedHost.Current, allLimits, scaling: true));
        Check(!VideoPolicy.ValidGrant(initialRequest, negotiatedHost.Current, VideoPolicyLimits.None, scaling: true));
        Check(!VideoPolicy.ValidGrant(initialRequest, initialRequest with { FramesPerSecond = 61 },
            VideoPolicyLimits.None, scaling: true));
        Check(!VideoPolicy.ValidGrant(initialRequest, initialRequest with { Bitrate = 13_000_000 },
            VideoPolicyLimits.None, scaling: true));
        Check(!VideoPolicy.ValidGrant(initialRequest with { MaximumHeight = 720 }, initialRequest,
            VideoPolicyLimits.Resolution, scaling: true));
        Check(!VideoPolicy.ValidGrant(initialRequest, initialRequest with { MaximumHeight = null },
            VideoPolicyLimits.None, scaling: true));
        Check(VideoPolicy.ValidGrant(initialRequest, initialRequest with { MaximumHeight = null },
            VideoPolicyLimits.None, scaling: false));
        Reject(()=>host.Request(Request(initial, 9)));Reject(()=>viewer.Accept(Frame(1_000_001)));
        Check(!viewer.Accept(Frame(5)) && !viewer.Accept(Frame(1)));
        var fallbackHost = new HostVideoSettings(clock);
        var fallbackViewer = new ViewerVideoSettings(initial, clock);
        fallbackViewer.Presented(Frame(1));
        var crossed = Request(fallbackViewer.Request(30, 6_000_000), 13);
        fallbackViewer.BindRequestSequence(crossed.Sequence);
        var fallback = fallbackHost.CommitFallback(initial, EncoderFallbackReason.HardwareFailed);
        Check(fallback.Sequence == 0 && fallback.Kind == VideoSettingsProtocol.FallbackKind);
        Check(!fallbackViewer.Accept(Frame(2)) && fallbackViewer.Receive(fallback) && fallbackViewer.Pending);
        Reject(() => fallbackViewer.Receive(fallback));
        fallbackHost.Request(crossed);
        Check(fallbackHost.Pending is { Generation: 3, Bitrate: 6_000_000 });
        Check(!fallbackViewer.Receive(fallbackHost.Commit(fallbackHost.Pending!)));
        fallbackViewer.Presented(Frame(3));
        Check(!fallbackViewer.Pending && fallbackViewer.Current == fallbackHost.Current);
        var requestedFallbackHost = new HostVideoSettings(clock);
        var requestedFallbackViewer = new ViewerVideoSettings(initial, clock);
        requestedFallbackViewer.Presented(Frame(1));
        var inFlight = Request(requestedFallbackViewer.Request(30, 6_000_000), 14);
        requestedFallbackViewer.BindRequestSequence(inFlight.Sequence);
        requestedFallbackHost.Request(inFlight);
        var requestedFallback = requestedFallbackHost.CommitFallback(requestedFallbackHost.Pending!, EncoderFallbackReason.HardwareFailed);
        Reject(() => requestedFallbackViewer.Receive(requestedFallback with { Code = 255 }));
        Reject(() => requestedFallbackViewer.Receive(requestedFallback with
        {
            VideoSettings = requestedFallback.VideoSettings! with { Bitrate = 1_000_000 }
        }));
        Check(requestedFallback.Sequence == inFlight.Sequence && requestedFallbackViewer.Receive(requestedFallback));
        Check(requestedFallbackViewer.Pending && !requestedFallbackViewer.Ready);
        requestedFallbackViewer.Presented(Frame(2));
        Check(!requestedFallbackViewer.Pending && requestedFallbackViewer.Current == requestedFallbackHost.Current);
        var scaledViewer = new ViewerVideoSettings(initial, clock, allowScaling: true);
        scaledViewer.Presented(Frame(1));
        scaledViewer.Request(30, 8_000_000, 1080);
        scaledViewer.BindRequestSequence(10);
        Check(scaledViewer.Accept(Frame(1), out var originalCap) && originalCap is null);
        Check(!scaledViewer.Accept(Frame(2), out var unconfirmedCap) && unconfirmedCap is null);
        var scaledState = new Packet(VideoSettingsProtocol.StateKind, 10, VideoVersion: VideoSettingsProtocol.Version,
            VideoSettings: initial with { Generation = 2, MaximumHeight = 720 }, VideoLimits: VideoPolicyLimits.Resolution);
        Reject(() => scaledViewer.Receive(scaledState with { VideoSettings = initial with { Generation = 2, MaximumHeight = 1440 } }));
        Reject(() => scaledViewer.Receive(scaledState with { VideoSettings = initial with { Generation = 2 }, VideoLimits = VideoPolicyLimits.None }));
        Check(scaledViewer.Receive(scaledState));
        Check(scaledViewer.Accept(Frame(2), out var pendingCap) && pendingCap == 720);
        var scalingDisplay = new DisplayViewerSession(new(
            [new("screen", new(-3840, 0, 3840, 2160), 0, 144, 144, true, false)], ["screen"], "screen", 1));
        var reducedFrame = Frame(2) with { DisplayGeneration = 1, Width = 1280, Height = 720 };
        Check(scalingDisplay.AcceptFrame(reducedFrame, pendingCap));
        Reject(() => scalingDisplay.AcceptFrame(reducedFrame));
        Reject(() => scalingDisplay.AcceptFrame(reducedFrame with { Width = 1278 }, pendingCap));
        Check(scalingDisplay.Snapshot.Displays[0].Bounds == new DisplayBounds(-3840, 0, 3840, 2160));
        scaledViewer.Presented(Frame(2));
        Check(!scaledViewer.Accept(Frame(1), out _));
        Check(scaledViewer.Accept(Frame(2), out var acceptedCap) && acceptedCap == 720);
        var pacer = new VideoFramePacer(clock);
        Check(pacer.Delay(30) == TimeSpan.Zero);
        pacer.Started();
        Check(pacer.Delay(30) == TimeSpan.FromTicks(333_334));
        clock.Advance(10);
        Check(pacer.Delay(30) == TimeSpan.FromTicks(233_334));
        clock.Advance(24);
        Check(pacer.Delay(30) == TimeSpan.Zero);
        pacer.Started();
        Check(pacer.Delay(60) == TimeSpan.FromTicks(166_667));
        clock.Advance(100);
        Check(pacer.Delay(60) == TimeSpan.Zero && pacer.Delay(5) == TimeSpan.FromMilliseconds(100));
        Reject(() => pacer.Delay(4));
        Reject(() => pacer.Delay(145));
        pacer.Started();
        Check(pacer.Delay(120) == TimeSpan.FromTicks(83_334) && pacer.Delay(144) == TimeSpan.FromTicks(69_445));
        long captureStarted = clock.GetTimestamp();
        clock.Advance(28);
        pacer.StartedAt(captureStarted);
        Check(pacer.Delay(30) == TimeSpan.FromTicks(53_334));
        clock.Advance(6);
        Check(pacer.Delay(30) == TimeSpan.Zero);
        using var bytes=new MemoryStream();await MediaProtocol.Write(bytes,Frame(3) with{DisplayGeneration=2});bytes.Position=0;var read=await MediaProtocol.Read(bytes,displayGeneration:true,videoGeneration:true);Check(read.VideoGeneration==3&&read.DisplayGeneration==2);
        foreach((bool display,bool video) in new[]{(false,true),(true,false),(false,false)}){bytes.Position=0;bool rejected=false;try{await MediaProtocol.Read(bytes,displayGeneration:display,videoGeneration:video);}catch(InvalidDataException){rejected=true;}Check(rejected);}
        using var old=new MemoryStream();await MediaProtocol.Write(old,Frame(0));old.Position=0;Check((await MediaProtocol.Read(old)).VideoGeneration==0);old.Position=0;bool refused=false;try{await MediaProtocol.Read(old,videoGeneration:true);}catch(InvalidDataException){refused=true;}Check(refused);
        return count;
    }
}