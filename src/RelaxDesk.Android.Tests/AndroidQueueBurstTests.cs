using RelaxDesk.Core.Media;
using RelaxDesk.Mobile.Media;

internal static class AndroidQueueBurstTests
{
    sealed class Clock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }
    public static async Task<int> Run()
    {
        int checks = 0;
        void Check(bool pass, string why) { if (!pass) throw new Exception(why); checks++; }
        byte[] key = [0,0,0,1,0x67,0x42,0,0,1,0x68,0xce,0,0,0,1,0x65,0x88];
        MediaFrame Frame(int n, bool idr=false) => new(MediaCodec.H264,n,n*166666L,640,360,idr,true,1000,2000,[],idr?key:[0,0,1,0x41,0x9a],1,1);
        var clock = new Clock(); int requests = 0;
        var retryClock = new Clock();
        int retries = 0;
        var startup = new BoundedAvcQueue(clock: retryClock, onKeyFrameNeeded: () => retries++);
        Check(!startup.TryEnqueue(Frame(2), out _) && retries == 1, "recover lost initial IDR");
        retryClock.Milliseconds = 119;
        startup.NotifyMissingTail();
        Check(retries == 1, "tail loss shares the bootstrap backoff");
        Check(!startup.TryEnqueue(Frame(3), out _) && retries == 1, "suppress duplicate requests");
        retryClock.Milliseconds = 120;
        Check(!startup.TryEnqueue(Frame(4), out _) && retries == 2, "retry lost replacement IDR");
        foreach (int ms in new[] { 339, 340, 989, 990, 2400 })
        {
            retryClock.Milliseconds = ms;
            startup.PollBootstrap();
            Check(startup.BootstrapStalled(TimeSpan.FromSeconds(2)) == (ms >= 340), "include detection delay only after three attempts");
            Check(startup.BootstrapStalled(TimeSpan.FromMilliseconds(ms)) == (ms >= 1500), "fallback only after prolonged bootstrap loss");
        }
        Check(retries == 4 && startup.WaitingForBootstrap, "bounded timer retries without deltas");
        Check(startup.TryEnqueue(Frame(5, true), out _) && retries == 4, "resume at fresh IDR");
        Check(!startup.BootstrapStalled(TimeSpan.FromSeconds(3)), "IDR clears fallback signal");
        retryClock.Milliseconds += 2000;
        startup.PollBootstrap();
        Check(retries == 4 && !startup.WaitingForBootstrap, "no refresh after recovery");
        var telemetry = new AndroidPipelineTelemetry();
        var queue = new BoundedAvcQueue(6,()=>requests++,telemetry.RecordDrop,clock:clock);
        // Six compressed frames arriving in one burst remain a continuous GOP.
        for(int n=1;n<=6;n++) Check(queue.TryEnqueue(Frame(n,n==1),out _),"A bounded burst must not destroy continuity");
        for(int n=1;n<=6;n++) Check(queue.TryDequeue(out var item)&&item.Frame.Sequence==n,"Decode burst in order without skipping dependencies");
        Check(requests==0 && queue.TotalDropped==0,"No IDR storm for a short burst");
        var switched = new BoundedAvcQueue(clock: clock);
        Check(switched.TryEnqueue(Frame(1, true), out _) && switched.TryEnqueue(Frame(2), out _), "Queue test frames before fallback");
        var dequeued = await switched.DequeueAsync(default) ?? throw new IOException("Missing pending frame");
        Check(switched.IsCurrent(dequeued), "Dequeued frame belongs to the current path");
        switched.RequestRecovery();
        Check(!switched.IsCurrent(dequeued) && switched.Depth == 0, "Fallback invalidates pending and queued frames from the previous path");
        Check(!switched.TryEnqueue(Frame(3), out _) && switched.TryEnqueue(Frame(4, true), out _), "Fallback waits for an IDR");
        var replacement = await switched.DequeueAsync(default) ?? throw new IOException("Missing fallback keyframe");
        Check(switched.IsCurrent(replacement) && replacement.Action == FrameAction.Reconfigure, "Fallback keyframe reconfigures the decoder");
        int handoffRequests = 0;
        var handoff = new BoundedAvcQueue(clock: clock, onKeyFrameNeeded: () => handoffRequests++);
        handoff.TryEnqueue(Frame(1, true), out _);
        var old = await handoff.DequeueAsync(default) ?? throw new IOException("Expected initial key");
        handoff.TryEnqueue(Frame(2), out _);
        Check(handoff.TryEnqueuePathStart(Frame(3, true), out _) && !handoff.IsCurrent(old) &&
              handoff.Depth == 1 && handoffRequests == 0, "A complete handoff IDR needs no second refresh");
        Check(handoff.TryDequeue(out var accepted) && accepted.Action == FrameAction.Reconfigure &&
              handoff.IsCurrent(accepted), "Handoff starts a new decoder generation");
        Check(!handoff.TryEnqueuePathStart(Frame(4, true) with { Data = [0,0,1,0x41] }, out _) &&
              handoff.WaitingForBootstrap && handoffRequests == 1, "Malformed candidate requests one replacement");
        Check(!handoff.TryEnqueue(Frame(5), out _) && handoffRequests == 1 &&
              handoff.TryEnqueue(Frame(6, true), out _), "Reject dependent data and keep recovery backoff");
        Check(!handoff.TryEnqueuePathStart(Frame(6, true), out _) && handoffRequests == 2,
              "Stale candidate cannot satisfy recovery");
        queue.TryEnqueue(Frame(7,true),out _);queue.TryEnqueue(Frame(8),out _);
        clock.Milliseconds=50;
        Check(!queue.TryDequeue(out _),"Never submit a dependency chain resident for 50 ms");
        Check(requests==1 && queue.DroppedExpired==2 && telemetry.Sample().DroppedExpired==2,"Expire and account for the whole chain");
        Check(!queue.TryEnqueue(Frame(9),out var reason)&&reason==VideoDropReason.AwaitingKeyFrame,"Expiry cannot resume at a dependent frame");
        Check(queue.TryEnqueue(Frame(10,true),out _) && queue.TryDequeue(out var recovered) && recovered.Frame.Sequence==10,"Fresh IDR resumes decoding");
        queue.TryEnqueue(Frame(11,true),out _);clock.Milliseconds=101;
        Check(!queue.TryEnqueue(Frame(12),out _) && requests==2,"Expiry discovered by the receiver requests recovery");
        queue.TryEnqueue(Frame(13,true),out _);clock.Milliseconds=151;
        using var stop = new CancellationTokenSource();
        var pending = queue.DequeueAsync(stop.Token).AsTask();
        Check(!pending.IsCompleted && requests==3,"Async consumer also refuses expired frames");
        queue.TryEnqueue(Frame(14,true),out _);
        Check((await pending.WaitAsync(TimeSpan.FromSeconds(2)))?.Frame.Sequence==14,"Async consumer wakes for replacement IDR");
        queue.TryEnqueue(Frame(15,true),out _);clock.Milliseconds=201;
        Check(queue.TryEnqueue(Frame(16,true),out _) && requests==3,"An incoming IDR itself satisfies expiry recovery");
        clock.Milliseconds=251;
        Check(!queue.TryEnqueue(Frame(16,true),out _) && requests==4,"Expiry still requests an IDR when the next received frame is stale");
        Check(queue.TotalDropped==telemetry.Sample().TotalDropped,"Drop totals include every expiry and dependency discard");
        queue.Complete();
        Check(await queue.DequeueAsync(default) is null,"Completion remains bounded after expired queue signals");

        var diagnostics = new AndroidPipelineDiagnostics(clock);
        diagnostics.Received(Frame(1,true),1);clock.Milliseconds+=20;diagnostics.Received(Frame(2),2);
        clock.Milliseconds++;diagnostics.Received(Frame(3),3);
        diagnostics.Submitted();diagnostics.Output(.25);
        for(int n=0;n<2048;n++)diagnostics.Add("test_stage",n);
        diagnostics.Add("test_stage",double.NaN);
        var sample=diagnostics.Snapshot();
        Check(sample.Received==3 && sample.Submitted==1 && sample.Output==1 && sample.PeakQueueDepth==3 && sample.BurstArrivals==1,"Separate receiver, decoder and burst counters");
        Check(sample.Stages.Single(s=>s.Name=="surface_submit").P95Milliseconds==.25,"Surface submission has its own timing sample");
        var stage=sample.Stages.Single(s=>s.Name=="test_stage");
        Check(stage.Samples==1024 && stage.P50Milliseconds==1535 && stage.P95Milliseconds==1996,"Bounded recent stage percentiles reject invalid values");
        Check(sample.Stages.Single(s=>s.Name=="arrival_excess").P95Milliseconds>3,"Arrival excess compares intervals without synchronizing clock origins");
        return checks;
    }
}
