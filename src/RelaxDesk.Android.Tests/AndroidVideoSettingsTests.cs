using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Mobile.Media;

internal static class AndroidVideoSettingsTests
{
    sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
    public static int Run()
    {
        int checks = 0;
        void Check(bool pass) { if (!pass) throw new Exception("Android video settings contract " + checks); checks++; }
        void Reject(Action action) { try { action(); } catch (InvalidDataException) { checks++; return; } throw new Exception("Invalid settings accepted"); }
        Check(RelaxDesk.Mobile.ControlHeartbeat.Cadence(false, true).TotalSeconds == 1);
        Check(RelaxDesk.Mobile.ControlHeartbeat.Cadence(true, true).TotalSeconds == 3);
        Check(RelaxDesk.Mobile.ControlHeartbeat.Cadence(false, false).TotalSeconds == 5);
        Check(AndroidVideoPreferences.ShouldOfferHdr(true, false, () => true));
        Check(!AndroidVideoPreferences.ShouldOfferHdr(true, false, () => false));
        Check(!AndroidVideoPreferences.ShouldOfferHdr(false, false, () => throw new Exception("No HEVC offer")));
        Check(!AndroidVideoPreferences.ShouldOfferHdr(true, true, () => throw new Exception("Forced SDR must skip HDR probing")));
        var clock = new Clock();
        List<Packet> sent = [];
        AndroidVideoSettings settings = null!;
        settings = new AndroidVideoSettings(VideoSettingsProtocol.Default, new(60,12_000_000), Send, clock);
        MediaFrame Frame(int generation) => new(MediaCodec.H264,generation,0,640,360,true,false,0,0,[],[],1,generation);
        void Ack(int fps,int bitrate,int generation) => settings.Receive(new(VideoSettingsProtocol.StateKind,sent.Count,VideoVersion:VideoSettingsProtocol.Version,VideoSettings:new(fps,bitrate,generation)));
        void Send(Packet packet)
        {
            sent.Add(packet);
            settings!.BindRequestSequence(sent.Count);
        }
        {
            var packets = new List<Packet>();
            var defaults = new AndroidVideoPreferences();
            var recommended = new AndroidVideoSettings(VideoSettingsProtocol.Default, defaults, packets.Add, clock,
                negotiatedPreferences: defaults, recommendationGop: 120);
            recommended.Presented(Frame(1));
            for (int i = 0; i <= 12; i++) recommended.Observe(new(i, 250, 20 * i, 100000 * i, 0, 0));
            Check(packets.Count == 0 && recommended.Recommendation == NetworkRefresh.Weak);
            recommended.ApplyRecommendation(NetworkRefresh.Stable);
            Check(packets.Count == 0);
            recommended.ApplyRecommendation(NetworkRefresh.Weak);
            recommended.ApplyRecommendation(NetworkRefresh.Weak);
            Check(packets.Count == 1 && packets[0].VideoSettings == VideoSettingsProtocol.Default with { Refresh = NetworkRefresh.Weak });
        }
        settings.Pump(); Check(sent.Count==0);
        settings.Presented(Frame(1));settings.Pump();
        Check(sent.Count==1 && sent[^1].VideoSettings==new VideoSettings(60,12_000_000,1));
        settings.Configure(new(15,2_000_000));settings.Configure(new(24,4_000_000));
        settings.Presented(Frame(2));settings.Pump();Check(sent.Count==1);
        Reject(() => Ack(61,12_000_000,2));
        Reject(() => Ack(60,8_000_000,2));
        Check(settings.Pending && settings.Current.Generation == 1 && !settings.Accept(Frame(2)));
        Ack(60,12_000_000,2);settings.Pump();Check(sent.Count==1);
        settings.Presented(Frame(2));
        clock.Seconds++;settings.Pump();Check(sent.Count==2 && sent[^1].VideoSettings==new VideoSettings(24,4_000_000,2));
        Check(!settings.Accept(Frame(1)));
        Ack(24,4_000_000,3);clock.Seconds++;settings.Pump();Check(settings.Pending);
        settings.Presented(Frame(3));settings.Pump();Check(!settings.Pending);
        Reject(()=>Ack(24,4_000_000,3));Reject(()=>settings.Accept(Frame(1_000_001)));
        Check(!settings.Accept(Frame(4)));
        Check(settings.Receive(new(VideoSettingsProtocol.FallbackKind, Code: (int)EncoderFallbackReason.HardwareFailed,
            VideoVersion: VideoSettingsProtocol.Version, VideoSettings: new(24,4_000_000,4))));
        Check(settings.RuntimeFallbackDescription is null);
        Check(!settings.Accept(Frame(3)) && settings.Accept(Frame(4)));
        settings.Presented(Frame(3));
        Check(settings.RuntimeFallbackDescription is null);
        settings.Presented(Frame(4));
        Check(settings.RuntimeFallbackDescription == RelaxDesk.Core.Localization.Strings.Get("Viewer.HardwareEncoderFailed"));
        Reject(()=>settings.Configure(new(0,8_000_000)));Reject(()=>settings.Configure(new(30,100_000_001)));
        sent.Clear();clock.Seconds=0;
        settings=new(VideoSettingsProtocol.Default,new(60,16_000_000,true),Send,clock);
        settings.Presented(Frame(1));settings.Pump();Check(sent.Count==0);
        void Sample(int second,double rtt)=>settings.Observe(new(second,rtt,second*30,second*1_000_000L,0,0));
        Sample(0,10);Sample(5,100);Sample(10,100);
        Check(sent.Count==1 && sent[^1].VideoSettings==new VideoSettings(22,6_000_000,1));
        Ack(22,6_000_000,2);settings.Presented(Frame(2));clock.Seconds=11;
        for(int second=15;second<=40;second+=5) Sample(second,10);
        Check(sent.Count==2 && sent[^1].VideoSettings==new VideoSettings(27,7_500_000,2));
        sent.Clear();settings=new(VideoSettingsProtocol.Default,new(),Send,clock);
        settings.Presented(Frame(1));settings.Pump();Sample(0,10);Sample(5,2000);Sample(10,2000);Check(sent.Count==0);
        settings=new(VideoSettingsProtocol.Default,new(60,16_000_000,true),Send,clock);
        settings.Presented(Frame(1));settings.Pump();
        for(int second=0;second<=60;second+=5)settings.Observe(new(second,10,1,1000,0,0));
        Check(sent.Count==0);
        // Enabling automatic mode honors lower user ceilings immediately.
        settings.Configure(new(15,2_000_000,true));
        Check(sent.Count==1 && sent[^1].VideoSettings==new VideoSettings(15,2_000_000,1));
        // Switching back to manual while that request is in flight waits safely.
        settings.Configure(new(60,12_000_000,false));
        Check(sent.Count==1);
        Ack(15,2_000_000,2);settings.Presented(Frame(2));clock.Seconds++;
        settings.Pump();Check(sent.Count==2 && sent[^1].VideoSettings==new VideoSettings(60,12_000_000,2));
        Reject(()=>settings.Receive(new(VideoSettingsProtocol.StateKind,sent.Count,VideoVersion:VideoSettingsProtocol.Version,
            VideoSettings:new(60,12_000_000,3),Text:"unexpected")));
        sent.Clear();
        settings = new(VideoSettingsProtocol.Default, new(60, 16_000_000, true), Send, clock);
        settings.Presented(Frame(1));
        settings.Pump();
        settings.Observe(new(0, 10, 1, 1000, 0, 0, HostSend: new(0, 0)));
        settings.Observe(new(5, 10, 100, 2000, 0, 0, HostSend: new(100, 10)));
        settings.Observe(new(10, 150, 200, 3000, 0, 1));
        settings.Observe(new(15, 150, 300, 4000, 0, 1));
        Check(sent.Count == 0); // UDP loss does not contaminate the TCP baseline.
        settings.Observe(new(20, 150, 400, 5000, 0, 1, HostQueue: new(0, 0, 0)));
        settings.Observe(new(25, 150, 500, 6000, 0, 1, HostQueue: new(0, 0, 1_600)));
        settings.Observe(new(30, 150, 600, 7000, 0, 1, HostQueue: new(0, 0, 3_200)));
        Check(sent.Count == 1 && sent[0].VideoSettings == new VideoSettings(22, 6_000_000, 1));
        sent.Clear();
        settings = new(VideoSettingsProtocol.Default, new(60, 16_000_000, true, AllowResolutionReduction: true), Send, clock, allowScaling: true);
        settings.Presented(Frame(1));
        settings.Pump();
        Check(sent.Single().VideoSettings == new VideoSettings(30, 8_000_000, 1, 1080));
        settings.Receive(new(VideoSettingsProtocol.StateKind, sent.Count, VideoVersion: VideoSettingsProtocol.Version, VideoSettings: new(30, 8_000_000, 2, 1080)));
        settings.Presented(Frame(2));
        clock.Seconds++;
        settings.Configure(new(30, 8_000_000, false));
        Check(sent.Count == 2 && sent[^1].VideoSettings == new VideoSettings(30, 8_000_000, 2));
        sent.Clear();
        // Clarity-first default: automatic quality without AllowResolutionReduction preserves target resolution.
        var clarityAuto = new AndroidVideoPreferences(60, 16_000_000, Automatic: true, MaximumHeight: 1440);
        Check(clarityAuto.RequestedSettings(allowScaling: true) == new VideoSettings(30, 8_000_000, 1, 1440));
        sent.Clear();
        var manual = new AndroidVideoPreferences(30, 8_000_000, MaximumHeight: 720);
        settings = new(VideoSettingsProtocol.Default, manual, Send, clock, allowScaling: true);
        settings.Presented(Frame(1));
        settings.Pump();
        Check(sent.Single().VideoSettings is { MaximumHeight: 720 });
        sent.Clear();
        settings = new(VideoSettingsProtocol.Default, manual, Send, clock);
        settings.Presented(Frame(1));
        settings.Pump();
        Check(sent.Count == 0); // Older Host receives no scaling request.
        Reject(() => (manual with { MaximumHeight = 900 }).Validate());
        var offered = new AndroidVideoPreferences(60, 12_000_000, MaximumHeight: 2160);
        settings = new(offered.RequestedSettings(true), offered, Send, clock, allowScaling: true, negotiatedPreferences: offered);
        settings.Presented(Frame(1));
        settings.Observe(new(0, 20, 1, 0, 0, 0, UsesDatagramVideo: true));
        Check(!settings.OnLargeFrameLoss(1));
        settings.Observe(new(2, 20, 10, 0, 0, 1, UsesDatagramVideo: true));
        Check(!settings.OnLargeFrameLoss(2) && !settings.OnLargeFrameLoss(8));
        Check(!settings.OnLargeFrameLoss(8.01) && !settings.OnLargeFrameLoss(8.5) && !settings.LargeFrameProtection);
        Check(settings.OnLargeFrameLoss(9) && settings.LargeFrameProtection);
        Check(sent.Single().VideoSettings == new VideoSettings(60, 5_000_000, 1, 1080));
        settings.Receive(new(VideoSettingsProtocol.StateKind, 1, VideoVersion: VideoSettingsProtocol.Version,
            VideoSettings: new(60, 5_000_000, 2, 1080)));
        settings.Presented(Frame(2));
        clock.Seconds++;
        settings.Pump(68);
        Check(sent.Count == 1);
        settings.Pump(69);
        Check(sent.Count == 1); // A timer alone cannot prove recovery.
        void Healthy(int second)
        {
            settings.Observe(new(second - 5, 40, second - 5, 0, 0, 0, UsesDatagramVideo: true));
            settings.Observe(new(second, 50, second, 0, 0, 0, UsesDatagramVideo: true));
            settings.Pump(second);
        }
        void PresentChange(int generation)
        {
            settings.Receive(new(VideoSettingsProtocol.StateKind, sent.Count, VideoVersion: VideoSettingsProtocol.Version,
                VideoSettings: sent.Last().VideoSettings! with { Generation = generation }));
            settings.Presented(Frame(generation));
            clock.Seconds++;
        }
        Healthy(76);
        Check(sent.Count == 2 && sent.Last().VideoSettings == new VideoSettings(60, 6_000_000, 2, 2160));
        settings.Observe(new(77, 350, 77, 0, 0, 0, UsesDatagramVideo: true));
        Check(sent.Count == 2); // Wait until the in-flight change is presented.
        PresentChange(3);
        settings.Pump(78);
        Check(sent.Last().VideoSettings == new VideoSettings(60, 5_000_000, 3, 1080));
        PresentChange(4);
        Healthy(138);
        Check(sent.Count == 3); // First failed high probe: wait 120 seconds.
        Check(settings.OnLargeFrameLoss(139));
        Check(sent.Last().VideoSettings == new VideoSettings(60, 4_000_000, 4, 720));
        PresentChange(5);
        Healthy(199);
        Check(sent.Last().VideoSettings == new VideoSettings(60, 5_000_000, 5, 1080));
        PresentChange(6);
        Healthy(229);
        PresentChange(7);
        Check(settings.OnLargeFrameLoss(231));
        PresentChange(8);
        Healthy(351);
        Check(sent.Count == 7 && settings.Current.MaximumHeight == 1080);
        Healthy(471);
        PresentChange(9);
        Healthy(501);
        Check(sent.Last().VideoSettings == new VideoSettings(60, 9_000_000, 9, 2160));
        PresentChange(10);
        Healthy(531);
        Check(!settings.LargeFrameProtection && sent.Last().VideoSettings == offered.RequestedSettings(true, 10));
        sent.Clear();
        var qhd = offered with { MaximumHeight = 1440 };
        settings = new(qhd.RequestedSettings(true), qhd, Send, clock, allowScaling: true, negotiatedPreferences: qhd);
        settings.Presented(Frame(1));
        settings.OnLargeFrameLoss(1);
        Check(settings.OnLargeFrameLoss(2));
        PresentChange(2);
        settings.Observe(new(5, 30, 150, 2000000, 0, 1, UsesDatagramVideo: false));
        Check(sent.Count == 1 && settings.Current.MaximumHeight == 1080);
        Check(settings.OnLargeFrameLoss(7));
        PresentChange(3);
        void Busy(int sec)
        {
            settings.Observe(new(sec, 45, sec * 28, sec * 450000L, 0, 2,
                HostSend: new((ulong)sec * 1000, (ulong)sec), UsesDatagramVideo: true));
            settings.Pump(sec);
        }
        foreach (var sec in new[] { 12, 17, 22, 27 }) Busy(sec);
        Check(sent.Last().VideoSettings?.MaximumHeight == 1080);
        PresentChange(4);
        Check(settings.OnLargeFrameLoss(28));
        PresentChange(5);
        foreach (var sec in new[] { 33, 38, 43, 48 }) Busy(sec);
        Check(sent.Last().VideoSettings?.MaximumHeight == 1080);
        PresentChange(6);
        foreach (var sec in new[] { 53, 58, 63, 68 }) Busy(sec);
        Check(sent.Last().VideoSettings is { MaximumHeight: 1440, Bitrate: 6_000_000 });
        sent.Clear();
        var hd = offered with { MaximumHeight = 1080 };
        settings = new(hd.RequestedSettings(true), hd, Send, clock, allowScaling: true, negotiatedPreferences: hd);
        settings.Presented(Frame(1));
        Check(!settings.OnLargeFrameLoss(1) && settings.OnLargeFrameLoss(2));
        PresentChange(2);
        Healthy(62);
        Check(sent.Last().VideoSettings == new VideoSettings(60, 5_000_000, 2, 1080));
        PresentChange(3);
        Check(settings.OnLargeFrameLoss(64));
        PresentChange(4);
        Check(!settings.OnLargeFrameLoss(66));
        Healthy(126);
        Check(sent.Count == 3 && settings.Current.MaximumHeight == 720);
        Healthy(184);
        Check(sent.Count == 4 && sent.Last().VideoSettings?.MaximumHeight == 1080);
        PresentChange(5);
        Check(settings.OnLargeFrameLoss(185));
        PresentChange(6);
        Healthy(305);
        Check(sent.Count == 5);
        Healthy(425);
        Check(sent.Count == 6 && sent.Last().VideoSettings?.MaximumHeight == 1080);
        sent.Clear();
        settings = new(offered.RequestedSettings(true), offered, Send, clock, allowScaling: true, negotiatedPreferences: offered);
        settings.Presented(Frame(1));
        settings.OnLargeFrameLoss(0);
        Check(settings.OnLargeFrameLoss(1));
        PresentChange(2);
        void ObserveClean(int second, ulong lost) => settings.Observe(new(second, 35, second, second * 1024L, 0, 0,
            HostSend: new((ulong)second * 10, lost), UsesDatagramVideo: true));
        foreach (int second in new[] { 6, 11, 16 }) ObserveClean(second, 0);
        ObserveClean(21, 1);
        settings.Pump(21);
        Check(sent.Count == 1);
        foreach (int second in new[] { 26, 31, 36 }) ObserveClean(second, 1);
        settings.Pump(36);
        Check(sent.Count == 2 && sent.Last().VideoSettings is { MaximumHeight: 2160, Bitrate: 6_000_000 });
        PresentChange(3);
        Healthy(56);
        Check(sent.Last().VideoSettings is { MaximumHeight: 2160, Bitrate: 9_000_000 });
        PresentChange(4);
        Check(settings.OnLargeFrameLoss(63) && sent.Last().VideoSettings is { MaximumHeight: 2160, Bitrate: 6_000_000 });
        PresentChange(5);
        Healthy(90);
        Check(sent.Count == 4);
        Check(settings.OnLargeFrameLoss(91) && sent.Last().VideoSettings is { MaximumHeight: 1080, Bitrate: 5_000_000 });
        sent.Clear();
        settings = new(offered.RequestedSettings(true), offered, Send, clock, allowScaling: true, negotiatedPreferences: offered);
        settings.Presented(Frame(1));
        settings.ReduceAfterStall(1);
        Check(sent.Count == 0);
        Check(!settings.OnLargeFrameLoss(2));
        settings.ReduceAfterStall(3);
        Check(sent.Single().VideoSettings is { MaximumHeight: 1080, Bitrate: 5_000_000 });
        sent.Clear();
        Check(offered.RequestedSettings(allowScaling: true) == new VideoSettings(60, 12_000_000, 1, 2160));
        Check(offered.RequestedSettings(allowScaling: false) == new VideoSettings(60, 12_000_000, 1));
        Check((offered with { Automatic = true, AllowResolutionReduction = true }).RequestedSettings(allowScaling: true) == new VideoSettings(30, 8_000_000, 1, 1080));
        Check((offered with { Automatic = true }).RequestedSettings(allowScaling: true) == new VideoSettings(30, 8_000_000, 1, 2160));
        var negotiated = new VideoSettings(15, 2_000_000, 1, 720);
        const VideoPolicyLimits negotiatedLimits = VideoPolicyLimits.FrameRate | VideoPolicyLimits.Bitrate | VideoPolicyLimits.Resolution;
        settings = new(negotiated, offered, Send, clock, allowScaling: true, initialLimits: negotiatedLimits,
            negotiatedPreferences: offered);
        settings.Presented(Frame(1));
        settings.Pump();
        Check(sent.Count == 0 && !settings.Pending && settings.Current == negotiated &&
            settings.LimitDescription == VideoPolicy.DescribeLimits(negotiated, negotiatedLimits));
        var adaptiveOffer = offered with { Automatic = true, AllowResolutionReduction = true };
        settings = new(negotiated, adaptiveOffer, Send, clock, allowScaling: true, initialLimits: negotiatedLimits,
            negotiatedPreferences: adaptiveOffer);
        settings.Presented(Frame(1));
        for (int second = 0; second <= 30; second += 5) Sample(second, 10);
        Check(sent.Count == 0 && settings.Current == negotiated && !settings.Pending);
        settings.Configure(offered);
        Check(sent.Single().VideoSettings == offered.RequestedSettings(allowScaling: true));
        sent.Clear();
        var changedDuringConnect = new AndroidVideoPreferences(10, 1_000_000, MaximumHeight: 720);
        settings = new(negotiated, changedDuringConnect, Send, clock, allowScaling: true, initialLimits: negotiatedLimits,
            negotiatedPreferences: offered);
        settings.Pump();
        Check(sent.Count == 0 && settings.Pending);
        settings.Presented(Frame(1));
        settings.Pump();
        Check(sent.Single().VideoSettings == changedDuringConnect.RequestedSettings(allowScaling: true));
        sent.Clear();
        settings = new(VideoSettingsProtocol.Default, adaptiveOffer, Send, clock, allowScaling: true,
            negotiatedPreferences: adaptiveOffer);
        settings.ReduceAfterStall(0);
        Check(sent.Count == 0);
        settings.Presented(Frame(1));
        settings.ReduceAfterStall(1);
        Check(sent.Single().VideoSettings is { FramesPerSecond: 22, Bitrate: 4_000_000, MaximumHeight: 720 });
        settings.ReduceAfterStall(22);
        Check(sent.Count == 1);
        sent.Clear();
        settings = new(VideoSettingsProtocol.Default, offered, Send, clock, negotiatedPreferences: offered);
        settings.Presented(Frame(1));
        settings.ReduceAfterStall(3);
        Check(sent.Count == 0);
        sent.Clear();
        var relayClock = new Clock();
        var relayPreferences = new AndroidVideoPreferences(30, 4_000_000, MaximumHeight: 1440);
        // The Viewer offers a height cap before it learns the console is locked.
        // Five seconds later only the negotiated bitrate and cadence may change.
        var lockedClock = new Clock();
        settings = new(new(15, 1_500_000, 1), relayPreferences, Send, lockedClock,
            allowScaling: false, negotiatedPreferences: relayPreferences, relayBootstrap: true);
        settings.Presented(Frame(1));
        lockedClock.Seconds = 5;
        settings.Pump(5);
        Check(sent.Single().VideoSettings == new VideoSettings(15, 4_000_000, 1));
        sent.Clear();
        settings = new(new(15, 1_500_000, 1, 1440), relayPreferences, Send, relayClock,
            allowScaling: true, negotiatedPreferences: relayPreferences, relayBootstrap: true);
        settings.Presented(Frame(1));
        relayClock.Seconds = 4;
        settings.Pump(40);
        Check(sent.Count == 0);
        relayClock.Seconds = 5;
        settings.Pump(41);
        settings.Pump(42);
        Check(sent.Count == 1 && sent[0].VideoSettings == new VideoSettings(15, 4_000_000, 1, 1440));
        settings.Receive(new(VideoSettingsProtocol.StateKind, 1, VideoVersion: VideoSettingsProtocol.Version,
            VideoSettings: new(15, 4_000_000, 2, 1440)));
        settings.Presented(Frame(2));
        relayClock.Seconds++;
        settings.Observe(new(45, 40, 20, 200000, 0, 1, Relay: true));
        settings.Observe(new(50, 350, 35, 400000, 0, 1, Relay: true));
        Check(sent.Count == 2 && sent.Last().VideoSettings == new VideoSettings(5, 288_000, 2, 1440));
        sent.Clear();
        var startup = new AndroidVideoPreferences(30, 8_000_000, Automatic: true);
        var initial = startup.StartupSettings(true, false);
        Check(initial == new VideoSettings(10, 512000, 1));
        Check(startup.StartupSettings(true, true) == VideoSettingsProtocol.Default);
        Check((startup with { Automatic = false }).StartupSettings(true, false) == VideoSettingsProtocol.Default);
        settings = new(initial, startup, Send, clock, negotiatedPreferences: startup, probeStartup: true);
        settings.Presented(Frame(1));
        for (int i = 0; i <= 2; ++i) settings.Observe(new(i, 20, 10 * i, 60000 * i, 0, 0));
        Check(sent.Single().VideoSettings == new VideoSettings(15, 1024000, 1));
        settings.Observe(new(3, 20, 30, 180000, 0, 0));
        Check(sent.Count == 1);
        sent.Clear();
        settings = new(initial, startup, Send, clock, negotiatedPreferences: startup, probeStartup: true);
        settings.Presented(Frame(1));
        for (int i = 1; i <= 4; ++i)
            settings.Observe(new(i, 20, 10 * i, 60000 * i, 0, 0,
                HostSend: new((ulong)i * 100, (ulong)i), UsesDatagramVideo: true));
        Check(sent.Count == 0);
        settings.Observe(new(5, 20, 50, 300000, 0, 0, HostSend: new(500, 5), UsesDatagramVideo: true));
        Check(sent.Single().VideoSettings == new VideoSettings(12, 640000, 1));
        foreach (bool viaRelay in new[] { false, true })
        {
            sent.Clear();
            var narrow = new AndroidVideoPreferences(10, 512000, Automatic: true);
            settings = new(new(10, 512000, 1), narrow, Send, clock, allowScaling: true,
                negotiatedPreferences: narrow, relayBootstrap: viaRelay);
            settings.Presented(Frame(1));
            for (int i = 0; i < 4; i++)
                settings.Observe(new(i, i == 2 ? 310 : 180, 3 * i, 30000 * i, 0, 0, new(0, 0, 0), Relay: viaRelay));
            Check(sent.Count == 0);
            settings = new(new(10, 512000, 1), narrow, Send, clock, allowScaling: true,
                negotiatedPreferences: narrow, relayBootstrap: viaRelay);
            settings.Presented(Frame(1));
            void NarrowSample(int i, double rtt, int path = 0) =>
                settings.Observe(new(i, rtt, i * 8, i * 60000, 0, path, Relay: viaRelay));
            NarrowSample(0, 15);
            NarrowSample(1, 300);
            NarrowSample(2, 20);
            NarrowSample(3, 180, 1);
            NarrowSample(4, 180, 1);
            Check(sent.Count == 0);
            NarrowSample(5, 240, 1);
            NarrowSample(6, 250, 1);
            Check(sent.Count == 1 && sent[0].VideoSettings is { FramesPerSecond: 5, Bitrate: 256000, MaximumHeight: null });
            Ack(5, 256000, 2);
            settings.Presented(Frame(2));
            clock.Seconds += 6;
            settings.Pump(7);
            Check(sent.Count == 1);
        }
        return checks;
    }
}
