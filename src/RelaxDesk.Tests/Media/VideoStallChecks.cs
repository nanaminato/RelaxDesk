using RelaxDesk.Core.Transport;
using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Media;
using static RelaxDesk.Core.Connection.VideoStallAction;

namespace RelaxDesk.Tests.Media;

internal static class VideoStallChecks
{
    private sealed class RetryClock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private sealed class Source(Func<CancellationToken, Task<MediaFrame>> read) : IVideoFrameChannel
    {
        public string TransportName => "TCP/TLS";
        public Task<MediaFrame> Read(CancellationToken cancellation) => read(cancellation);
        public Task Write(MediaFrame frame, CancellationToken cancellation) => throw new NotSupportedException();
    }

    public static async Task<int> Run()
    {
        int count = 0;
        var timer = new RetryClock { Milliseconds = 10000 };
        var latency = new MediaLatency(timer);
        latency.Presented(new(MediaCodec.H264, 1, 9_500_000, 16, 16, true, false, 5000, 2000, [], []));
        Check(latency.Read(LatencyStage.Video).Current is null, "legacy Host has no media clock");
        latency.Pong(20, 10_000_000);
        latency.Audio(9_400_000, 10);
        Check(latency.Read(LatencyStage.Video).Current == 65 && latency.Read(LatencyStage.Audio).Current == 80 &&
            latency.Read(LatencyStage.Skew).Current == 15, "media clock midpoint, capture and playout padding");
        latency.Pong(400, 9_000_000);
        Check(latency.Read(LatencyStage.Video).Current == 65, "prefer low RTT probe");
        timer.Milliseconds += 2100;
        Check(latency.Read(LatencyStage.Audio) is { Current: null, Mean: 80, P95: 80 }, "stale playback");
        timer.Milliseconds += 8000;
        Check(latency.Read(LatencyStage.Video) == default, "expire ten-second window");
        timer.Milliseconds += 20000;
        latency.Audio(310_000_000, 15);
        Check(latency.Read(LatencyStage.Audio) == default && latency.Read(LatencyStage.AudioQueue).Current == 15,
            "expired host clock hides estimates but preserves local output padding");
        Check(new VideoQueueStatistics(0, 0, 0) { Clock100Ns = -1 }.IsValid == false,
            "reject invalid host clock");
        for (int i = 1; i <= 20; i++) latency.Pong(i, null);
        Check(latency.Read(LatencyStage.Rtt) is { Mean: 10.5, P95: 19 }, "nearest rank P95");
        void Check(bool ok, string scenario)
        {
            if (!ok) throw new InvalidDataException($"Video stall recovery: {scenario}");
            count++;
        }

        using (var client = new SessionClient())
        {
            typeof(SessionClient).GetProperty(nameof(SessionClient.Video))!.SetValue(client,
                new TcpTlsVideoChannel(Stream.Null, false, false));
            foreach (var reason in new[] { "udp-return-silent", "udp-host-send-interrupted" })
                client.ObserveControlPong(new Packet("pong-v2", Sequence: 1, VideoFallbackReason: reason));
            bool rejected = false;
            try { client.ObserveControlPong(new Packet("pong-v2", Sequence: 1, VideoFallbackReason: "unknown")); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "unknown fallback reasons remain invalid");
        }

        var watchdog = new ProducerWatchdog();
        for (int i = 0; i <= 10; i++)
        {
            watchdog.Enter("capture-frame");
            Check(watchdog.Poll(i * 250) == ProducerAction.None, "idle capture polls count as progress");
        }
        Check(watchdog.Poll(3250) == ProducerAction.Refresh && watchdog.Poll(3500) == ProducerAction.None,
            "only one refresh request per blocked operation");
        Check(watchdog.Poll(4500) == ProducerAction.Reopen && watchdog.TakeReopen() && !watchdog.TakeReopen(),
            "capture owner consumes one rebuild");
        watchdog.Enter("video-pause");
        watchdog.Poll(4600);
        Check(watchdog.Poll(7400) == ProducerAction.None, "intentional pause is not a hang");
        watchdog.Enter("encode-submit");
        watchdog.Poll(7500);
        watchdog.Poll(8500);
        Check(watchdog.Poll(9600) == ProducerAction.None && !watchdog.TakeReopen(), "reopens have a cooldown");
        Check(QuicRecoveryProtocol.VideoRetryInterval(7, 6).TotalSeconds == 4 &&
            QuicRecoveryProtocol.VideoRetryInterval(8, 6).TotalSeconds == 7 &&
            QuicRecoveryProtocol.VideoRetryInterval(9, 6).TotalSeconds == 15,
            "stable recovery resets backoff without resetting attempt identities");
        var published = new ProducerWatchdog();
        published.BindProducer();
        Check(published.ProducerId == Environment.CurrentManagedThreadId, "probe must target the actual producer");
        published.Enter("post-publish");
        published.Poll(0);
        Check(published.Poll(750) == ProducerAction.Refresh && published.Poll(2000) == ProducerAction.Reopen &&
            published.TakeReopen() && !published.TakeReopen(), "post-publish stall arms owner-side rebuild");
        var metadataWatch = new ProducerWatchdog();
        metadataWatch.Enter("pointer-enqueue");
        metadataWatch.Poll(100);
        Check(metadataWatch.Poll(900) == ProducerAction.Refresh &&
            metadataWatch.TakeStaleMetadata() && !metadataWatch.TakeStaleMetadata(),
            "late metadata is discarded once");
        Check(metadataWatch.Poll(2400) == ProducerAction.None && !metadataWatch.TakeReopen(),
            "a pointer enqueue does not tear down graphics");
        metadataWatch.Enter("capture-color");
        metadataWatch.Poll(2500);
        metadataWatch.Poll(3500);
        Check(metadataWatch.Poll(4500) == ProducerAction.Reopen &&
            metadataWatch.TakeStaleMetadata() && metadataWatch.TakeReopen(), "stalled native metadata requests owner recovery");
        var relayClock = new RetryClock();
        var relay = new RelayVideoBudget(relayClock);
        var maximum = new VideoSettings(30, 20_000_000, 1);
        var initialRelay = RelayVideoBudget.Initial(maximum);
        Check(initialRelay == new VideoSettings(15, 1_500_000, 1), "Relay clarity-first bootstrap preserves resolution");
        Check(RelayVideoBudget.Initial(maximum, allowResolutionReduction: true) == new VideoSettings(20, 1_500_000, 1, 720),
            "Relay smoothness-first bootstrap caps to 720p");
        Check(RelayVideoBudget.Initial(new(10, 500000, 1, 720)) == new VideoSettings(10, 500000, 1, 720), "respect lower limits");
        Check(!RelayVideoBudget.PublicPeer(IPAddress.Parse("::ffff:192.168.1.2")) &&
            RelayVideoBudget.PublicPeer(IPAddress.Parse("2001:db8::1")), "separate LAN and routed startup");
        ConnectionQualitySample Feedback(int i) => new(i * 5, 45, i * 55, i * 550000, 0, 1, Relay:true);
        relayClock.Milliseconds = 4999;
        Check(relay.RestoreQuality(initialRelay, maximum) is null &&
            relay.Observe(Feedback(1), initialRelay, maximum) is null, "initial quality lasts five seconds");
        relayClock.Milliseconds++;
        var stepped = new VideoSettings(15, 4_000_000, 1);
        Check(relay.RestoreQuality(initialRelay, maximum) == stepped &&
            relay.RestoreQuality(initialRelay, maximum) is null, "bounded post-startup bitrate step preserves resolution");
        Check(relay.Observe(Feedback(1), stepped, maximum) is null, "baseline only");
        var low = relay.Observe(Feedback(2) with { RttMilliseconds = 300 }, stepped, maximum);
        Check(low is { FramesPerSecond: 9, Bitrate: 792_000, MaximumHeight: null },
            "pressure reduces cadence and aligns bitrate to throughput while preserving resolution");
        var optInLow = new RelayVideoBudget(relayClock, startup: false);
        Check(optInLow.Observe(Feedback(1), stepped, maximum, allowResolutionReduction: true) is null, "opt-in baseline");
        Check(optInLow.Observe(Feedback(2) with { RttMilliseconds = 300 }, stepped, maximum, allowResolutionReduction: true) is
            { FramesPerSecond: 9, Bitrate: 792_000, MaximumHeight: 720 },
            "opt-in resolution reduction lowers height under low throughput");
        Check(relay.Observe(Feedback(3), low!, maximum) is null &&
            relay.Observe(Feedback(4), low!, maximum) == stepped with { FramesPerSecond = 11, Bitrate = 1_042_000 },
            "recover cadence and bitrate smoothly");
        Check(relay.Observe(Feedback(5) with { TransportRevision = 2 }, low!, maximum) is null &&
            relay.DeliveredBitsPerSecond == 0 && !relay.StartupPending, "a path change does not restart low quality");
        var credit = new RelayFrameWindow();
        credit.Report(1, 100);
        Check(!credit.Wait(4, 101) && credit.Wait(5, 102) && !credit.Wait(5, 600) && credit.Wait(6, 605), "bounded TCP credit");
        Check(RelayFrameWindow.RecommendedWindow(20) == 4 && RelayFrameWindow.RecommendedWindow(80) == 3 &&
            RelayFrameWindow.RecommendedWindow(150) == 2 && credit.Wait(3, 606, maxInFlight: 2),
            "dynamic relay window shrinks under slow writes");
        credit.Report(5, 610);
        Check(!credit.Wait(6, 611) && !credit.Wait(12, 5800), "ack and expiration unblock capture");
        Check(RelayVideoBudget.WriteLimit(220000, true).TotalMilliseconds == 3000 &&
            RelayVideoBudget.WriteLimit(int.MaxValue, true).TotalMilliseconds == 4500 &&
            RelayVideoBudget.WriteLimit(int.MaxValue, true, firstFrame: true).TotalMilliseconds == 6000 &&
            RelayVideoBudget.WriteLimit(int.MaxValue, false).TotalMilliseconds == 2000, "bounded reliable IDR write budget");
        var jittery = new QuicReturnPathWatch();
        for (int i = 0; i < 9; i++)
            Check(!jittery.Observe(i * 20, i + 1, new QuicPathStatistics(30000, 15000, 1, 0, 0, new((ulong)i * 12, 0))),
                "allow delayed acknowledgements");
        Check(jittery.Observe(180, 10, new QuicPathStatistics(30000, 15000, 1, 0, 0, new(120, 0))),
            "bounded return grace");
        var rebuild = new BitrateRebuildPolicy();
        Check(!rebuild.ShouldRebuild(24000, 25500, 30000, false, 0, 12000) &&
              !rebuild.ShouldRebuild(24000, 25500, 30000, false, 30000, 42000), "skip small upward rebuilds");
        Check(!rebuild.ShouldRebuild(24000, 30000, 30000, false, 31000, 43000) &&
              rebuild.ShouldRebuild(24000, 30000, 30000, false, 43000, 55000), "require stable automatic upgrade");
        Check(rebuild.ShouldRebuild(24000, 25500, 30000, true, 44000, 1000) &&
              rebuild.ShouldRebuild(24000, 18000, 30000, false, 45000, 5000), "preserve explicit settings and protective reductions");
        Check(!rebuild.ShouldRebuild(30000, 22500, 30000, false, 50000, 12000, true) &&
              !rebuild.ShouldRebuild(30000, 22500, 30000, false, 57999, 20000, true) &&
              !rebuild.ShouldRebuild(30000, 22500, 30000, false, 58000, 20000, true) &&
              !rebuild.ShouldRebuild(30000, 16860, 30000, false, 59000, 20000, true),
              "transient or moderate queue pressure only paces the encoder");
        Check(!rebuild.ShouldRebuild(30000, 16860, 30000, false, 64999, 25000, true) &&
              !rebuild.ShouldRebuild(30000, 16860, 30000, false, 65000, 11999, true) &&
              rebuild.ShouldRebuild(30000, 16860, 30000, false, 65000, 12000, true) &&
              !rebuild.ShouldRebuild(16860, 16860, 30000, false, 80000, 15000, true),
              "stable severe pressure reduces rejected encoder rate once after cooldown");
        Check(BitrateRebuildPolicy.Pace(30, 30000, 16860, true) == 16 &&
              BitrateRebuildPolicy.Pace(30, 30000, 30000, true) == 30 &&
              BitrateRebuildPolicy.Pace(30, 30000, 16860, false) == 30 &&
              rebuild.ShouldRebuild(30000, 16860, 30000, false, 60000, 20000, false),
              "pace a rejected queue target until pressure clears or loss takes over");
        var queueRate = new QuicBitrateController();
        queueRate.ObserveProducerWait(1000, 0, 20);
        queueRate.ObserveProducerWait(2000, 200, 40);
        Check(queueRate.Target(30_000_000) == 30_000_000, "ignore one send backlog");
        queueRate.ObserveProducerWait(3000, 400, 60);
        Check(queueRate.TargetWithCause(30_000_000) == (22_500_000, true) && queueRate.Target(300_000) == 300_000,
            "ease recovered producer wait without shrinking thin links");
        for (int i = 1; i <= 8; i++) queueRate.ObserveProducerWait(3000 + i * 1000, 400, 60);
        Check(queueRate.Target(30_000_000) == 22_500_000, "silence cannot raise target");
        for (int i = 1; i <= 8; i++) queueRate.ObserveProducerWait(11000 + i * 1000, 400, 60 + 30 * i);
        Check(queueRate.Target(30_000_000) == 24_000_000, "recover slowly on active clear windows");

        var heavy = new QuicBitrateController();
        heavy.Observe(new QuicSendStatistics(100, 0), 10_000);
        int cleanLimit = heavy.RecommendedVideoSendLimit(20_000_000, 10_000);
        for (int i = 0; i <= 10; i++)
            heavy.ObserveProducerWait(1000 + i * 1000, 400 * i, 20 + 15 * i);
        Check(heavy.TargetWithCause(20_000_000) == (5_000_000, true) &&
              heavy.Target(5_000_000) == 2_800_000 && heavy.Target(4_000_000) == 4_000_000 &&
              heavy.RecommendedVideoSendLimit(20_000_000, 10_000) == cleanLimit,
              "heavy producer stalls reduce bitrate without reducing their own send credit");
        heavy.ObserveProducerWait(12000, 4200, 185);
        heavy.ObserveProducerWait(13000, 4400, 200);
        Check(heavy.Target(20_000_000) == 5_000_000, "moderate pressure cannot raise a reduced target");
        heavy.Observe(new QuicSendStatistics(200, 0), 100_000);
        Check(heavy.RecommendedVideoSendLimit(20_000_000, 100_000) < cleanLimit,
              "real RTT pressure still limits credit during a producer stall");

        var primary = new QuicBitrateController();
        var recoveredRate = primary.CreateRecoveryController();
        primary.OnCreditTimeout();
        Check(primary.TargetWithCause(20_000_000, standby: true) == (10_000_000, true) &&
              recoveredRate.Target(20_000_000) == 10_000_000, "TCP and a staged QUIC path inherit the producer cap");
        recoveredRate.OnCreditTimeout();
        Check(primary.TargetWithCause(20_000_000, standby: true) == (5_000_000, true) &&
              primary.CreateRecoveryController().Target(20_000_000) == 5_000_000 &&
              new QuicBitrateController().Target(20_000_000) == 20_000_000,
              "failed recovery backs off the same session without affecting a new session");
        for (int i = 0; i <= 8; i++) primary.ObserveProducerWait(1000 + 1000 * i, 0, 1 + 25 * i);
        Check(recoveredRate.Target(20_000_000) == 6_000_000, "active TCP samples can release the shared producer cap");
        for (ulong i = 0; i <= 6; i++) recoveredRate.Observe(new QuicSendStatistics(100 + i * 100, i * 40), 100_000);
        Check(recoveredRate.PreferReliableMedia && !primary.CreateRecoveryController().PreferReliableMedia &&
              primary.TargetWithCause(20_000_000, standby: true) == (6_000_000, true),
              "a fresh path never inherits QUIC loss history");

        var stopped = new VideoStallRecovery();
        stopped.Poll(0, true, 1, 1, 0, 1);
        stopped.Poll(250, true, 8, 8, 0, 2);
        stopped.Poll(500, true, 16, 16, 0, 3);
        Check(stopped.Poll(1000, true, 16, 16, 0, 4) == Probe && stopped.Acknowledge(4, 1020, false),
            "a healthy control reply does not prove continued video");
        Check(stopped.Poll(1250, true, 16, 16, 0, 5) == None &&
            stopped.Poll(1750, true, 16, 16, 0, 6) == Refresh, "bounded refresh after motion stops");
        stopped.Poll(2000, true, 17, 17, 0, 7);
        Check(stopped.Poll(10000, true, 17, 17, 0, 8) == None, "a lone refresh must not retrigger itself");

        var pathWatch = new QuicReturnPathWatch();
        static QuicPathStatistics PathSample(ulong rx, ulong tx, uint rtt = 9000) =>
            new(rtt, 1000, rx, 0, 0, new(tx, 0));
        for (int i = 0; i < 12; i++)
            Check(!pathWatch.Observe(i * 40, 1, PathSample(10, 10)), "idle does not arm a handoff");
        Check(!pathWatch.Observe(480, 2, PathSample(10, 30)), "single burst after idle");
        Check(!pathWatch.Observe(520, 3, PathSample(10, 40)), "wait full silence window");
        Check(pathWatch.PrepareKeyFrame, "prime refresh before switching");
        Check(pathWatch.Observe(560, 4, PathSample(10, 55)), "active low RTT return path stopped");
        Check(!pathWatch.Observe(600, 5, PathSample(11, 65)), "inbound traffic clears suspicion");
        Check(!pathWatch.Observe(760, 6, PathSample(11, 85)), "scheduler pause resets sample");
        for (int i = 0; i < 8; i++)
            Check(!pathWatch.Observe(800 + i * 40, i + 7, PathSample(11, (ulong)(100 + 20 * i), 85000)), "high RTT remains on normal policy");

        var recovering = new QuicReturnPathWatch(1000);
        for (int i = 0; i < 91; i++)
            Check(!recovering.Observe(1000 + i * 20, i + 1, PathSample(10, (ulong)(i * 12))) &&
                !recovering.PrepareKeyFrame, "ignore early recovery transients");
        for (int i = 1; i <= 10; i++)
        {
            Check(recovering.Observe(2800 + 20 * i, 91 + i, PathSample(10, (ulong)(1080 + i * 12))) == (i == 10),
                "rearm after recovery protection");
            Check(recovering.PrepareKeyFrame == (i == 3), "prime only once per outage");
        }

        var clock = new RetryClock();
        var recovery = new KeyFrameRecovery(clock);
        Check(!recovery.TryRequest(timer: true) && recovery.TryRequest(), "only loss starts a retry episode");
        foreach (int deadline in new[] { 120, 340, 990 })
        {
            clock.Milliseconds = deadline - 1;
            Check(!recovery.TryRequest(), "dependent frame respects backoff");
            clock.Milliseconds++;
            Check(recovery.TryRequest(timer: true) && !recovery.TryRequest(), "timer and tail loss cannot double request");
        }
        clock.Milliseconds = 2300;
        Check(!recovery.TryRequest(timer: true) && recovery.TryRequest(), "after burst only new loss can retry");
        Check(!recovery.IsStalled(TimeSpan.FromMilliseconds(1499)) && recovery.IsStalled(TimeSpan.FromMilliseconds(1500)),
            "standby threshold includes detection delay");
        recovery.Reset();
        Check(!recovery.Pending && !recovery.IsStalled(TimeSpan.FromSeconds(10)) && !recovery.TryRequest(timer: true),
            "accepted IDR stops retry and fallback");

        VideoStallRecovery Moving()
        {
            var state = new VideoStallRecovery();
            state.Poll(0, true, 1, 1, 0, 1);
            state.Poll(250, true, 2, 2, 0, 1);
            state.Poll(500, true, 3, 3, 0, 1);
            return state;
        }

        var stuck = Moving();
        Check(stuck.Poll(1000, true, 3, 3, 0, 10) == Probe, "probe stalled TCP");
        Check(stuck.Acknowledge(10, 1050, false, behind: true), "host ahead");
        Check(stuck.Poll(1250, true, 3, 3, 0, 11) == Refresh, "request independent frame first");
        Check(stuck.Poll(2750, true, 3, 3, 0, 11) == None, "give refresh time");
        Check(stuck.Poll(3000, true, 3, 3, 0, 11) == Rebind, "replace only video when still behind");

        var sample = new MediaFrame(MediaCodec.H264444, 1, 50, 1280, 720, true, false, 0, 0, [], new byte[6200]);
        new Random(42).NextBytes(sample.Data);
        foreach (var codec in new[] { MediaCodec.H264, MediaCodec.Hevc, MediaCodec.H264444,
                     MediaCodec.DeflateBgra, MediaCodec.DeflateBgraTiles })
        {
            var pieces = new List<ReadOnlyMemory<byte>>();
            var channel = new DatagramVideoChannel(1200,
                (bytes, _) => { pieces.Add(bytes.ToArray()); return ValueTask.CompletedTask; },
                _ => { var part = pieces[^1]; pieces.RemoveAt(pieces.Count - 1); return ValueTask.FromResult(part); });
            var test = sample with { Codec = codec, HardwareEncoded = codec == MediaCodec.Hevc };
            await channel.Write(test, default);
            pieces.RemoveAt(1);
            pieces.Reverse();
            var partial = pieces.ToArray();
            pieces.Clear();
            await channel.Write(test with { Sequence = 2 }, default);
            pieces.AddRange(partial);
            var intact = await channel.Read(default);
            Check(intact.Sequence == 2 && intact.Codec == codec && intact.Data.SequenceEqual(test.Data), $"loss/reorder {codec}");
            try
            {
                await channel.Write(test with { Codec = MediaCodec.DeflateBgraDelta, KeyFrame = false, HardwareEncoded = false }, default);
                Check(false, "unreliable delta");
            }
            catch (InvalidDataException) { Check(true, "rejected unreliable delta"); }
        }

        Check(!MediaProtocol.CanStartPath(sample with { KeyFrame = false }), "no 444 inter frame at switch");
        var retired = false;
        var wait = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = new ReplaceableTcpVideo(new Source(token => wait.Task.WaitAsync(token)), () => retired = true);
        var pending = path.Read(default);
        var offer = new Packet(TcpVideoRebindProtocol.Offer, 5, Text: new string('A', 64));
        Check(!path.Accept(offer) && path.Request(5) && !path.Request(6), "one requested replacement");
        Check(!path.Accept(offer with { Sequence = 4 }) && !path.Accept(offer with { Text = "bad" }), "reject invalid offer");
        Check(path.Accept(offer) && !path.Accept(offer), "reject replay");
        path.Publish(new Source(_ => Task.FromResult(sample)));
        Check(await pending.WaitAsync(TimeSpan.FromSeconds(1)) == sample && retired && path.Revision == 1, "replace blocked read");
        var idle = new VideoStallRecovery();
        idle.Poll(0, true, 0, 0, 0, 1);
        Check(idle.Poll(9000, true, 0, 0, 2, 1) == None, "no first frame");
        idle.Poll(9250, true, 1, 1, 2, 1);
        Check(idle.Poll(30000, true, 1, 1, 2, 1) == None, "static desktop");
        Check(idle.Poll(30250, true, 1, 1, 3, 2) == Probe, "input after idle");
        Check(!idle.Acknowledge(1, 30255, false), "unrelated heartbeat");
        Check(idle.Acknowledge(2, 30260, false) && !idle.Acknowledge(2, 30270, true), "one matching reply");
        Check(idle.Poll(30500, true, 1, 1, 3, 3) == Healthy, "static with quick pong");
        Check(idle.Poll(31000, true, 1, 1, 4, 3) == None, "rate limited");
        Check(idle.Poll(35500, true, 1, 1, 4, 3) == Probe, "new activity");
        idle.CancelProbe();
        Check(idle.Poll(41500, true, 1, 1, 4, 4) == None, "full control queue");

        var paused = Moving();
        Check(paused.Poll(1000, true, 3, 3, 0, 7) == Probe, "motion stopped");
        Check(paused.Poll(1250, false, 3, 3, 0, 8) == None && !paused.Acknowledge(7, 1300, false), "pause cancels");
        Check(paused.Poll(12000, true, 3, 3, 1, 8) == None, "resume resets baseline");

        var decoder = Moving();
        Check(decoder.Poll(1000, true, 6, 3, 0, 9) == Probe, "receive without output");
        Check(decoder.Poll(1250, true, 8, 3, 0, 10) == Refresh, "request keyframe");
        Check(decoder.Poll(6000, true, 20, 3, 0, 10) == Unresolved, "live media prevents reconnect");

        foreach (int duration in new[] { 500, 1000, 3000, 5000, 10000 })
        {
            var state = Moving();
            int refreshes = 0;
            for (int gap = 250; gap < duration; gap += 250)
            {
                var action = state.Poll(500 + gap, true, 3, 3, 0, 42);
                if (action == Refresh) refreshes++;
                if (action == Reconnect)
                {
                    Check(duration == 10000 && gap == 5500, "bounded dual silence");
                    break;
                }
                if (gap == 500) Check(action == Probe, "probe deadline");
            }
            Check(refreshes == (duration >= 3000 ? 1 : 0), "one refresh per interruption");
            if (duration <= 5000)
                Check(state.Poll(500 + duration, true, 4, 4, 1, 43) == (duration > 500 ? Resumed : None), "output restored");
            Check(!state.Acknowledge(42, 510 + duration, false), "stale reply ignored");
        }

        var slow = Moving();
        slow.Poll(1000, true, 3, 3, 0, 5);
        Check(slow.Acknowledge(5, 1850, false) && slow.Poll(2000, true, 3, 3, 0, 6) == Refresh, "slow reply");
        Check(slow.Poll(2250, true, 3, 3, 0, 6) == SlowReply, "slow control and no media");
        Check(slow.Poll(2500, true, 3, 3, 0, 6) == None, "one adaptation per stall");
        var quality = new AutomaticVideoQuality();
        Check(quality.ReduceAfterStall(3, VideoSettingsProtocol.Default, true) is
            { FramesPerSecond: 22, Bitrate: 4_000_000, MaximumHeight: 720 }, "bounded quality reduction");
        Check(quality.ReduceAfterStall(17, VideoSettingsProtocol.Default, true) is null, "quality cooldown");
        Check(quality.ReduceAfterStall(18, VideoSettingsProtocol.Default, false) is { MaximumHeight: null }, "scaling disabled");
        Check(quality.ReduceAfterStall(34, new(5, 100_000, 1, 720), true) is null, "quality floor");
        Check(slow.Poll(6000, true, 3, 3, 0, 6) == Unresolved, "responsive control prevents reconnect");
        var adaptive = new AutomaticVideoQuality();
        var reduced = adaptive.ReduceAfterStall(0, VideoSettingsProtocol.Default, true)!;
        VideoSettings? raised = null;
        for (int i = 0; i <= 3; i++)
            raised = adaptive.Observe(new(i * 5, 20, i * 110, i * 2_000_000, 0, 0, new(0, 0, 0)),
                reduced, 30, 8_000_000, true);
        Check(raised is { FramesPerSecond: > 22 and <= 30, Bitrate: > 4_000_000 and <= 8_000_000 },
            "stable delivery restores quality within saved limits");
        Check(slow.ProbeRttMilliseconds == 850, "probe telemetry");
        var failure = new VideoStallException();
        Check(!ConnectionRecovery.EvaluateTransportFailure(failure, false, false, false).Retry, "pin required");
        var retry = ConnectionRecovery.EvaluateTransportFailure(failure, true, false, false);
        Check(retry.Retry && retry.RecoveringNetwork && !retry.ForceTcp, "preserve chosen route");
        Check(ConnectionRecovery.EvaluateTransportFailure(new HostAdmissionException("admission-busy-v5"),
            true, false, retry.RecoveringNetwork).Retry, "previous session still closing");

        // Send real wire packets over loopback. The synthetic clock controls the stall, not socket timing.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new TcpClient();
        await viewer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
        using var host = await listener.AcceptTcpClientAsync(timeout.Token);
        var loop = Moving();
        Check(loop.Poll(1000, true, 3, 3, 0, 22) == Probe, "loopback probe");
        await Wire.Write(viewer.GetStream(), new Packet("ping-v2", 22, QueryVideoQueue: true), timeout.Token);
        var ping = await SessionControl.Read(host.GetStream(), timeout.Token);
        Check(ping is { Kind: "ping-v2", QueryVideoQueue: true }, "queue query on wire");
        await Wire.Write(host.GetStream(), new Packet("pong-v2", ping.Sequence, VideoQueue: new(1, 0, 0)), timeout.Token);
        var pong = await SessionControl.Read(viewer.GetStream(), timeout.Token);
        Check(loop.Acknowledge(pong.Sequence, 1050, pong.VideoQueue is { Depth: > 0 }) &&
            loop.Poll(1250, true, 3, 3, 0, 23) == Refresh, "host backlog");
        await Wire.Write(viewer.GetStream(), new Packet("keyframe-v2", 23), timeout.Token);
        Check((await SessionControl.Read(host.GetStream(), timeout.Token)).Kind == "keyframe-v2", "refresh on wire");
        return count;
    }
}
