using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Media;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Tests.Media;

internal static class PeriodicVideoBlurChecks
{
    public static async Task<int> Run()
    {
        int count = 0;
        void Check(bool ok, string name)
        {
            if (!ok) throw new IOException($"Periodic blur contract failed: {name}");
            ++count;
        }

        foreach (var codec in Enum.GetValues<MediaCodec>())
        foreach (int flags in Enumerable.Range(0, 4))
        {
            bool required = VideoWriteBarrier.Required(codec, (flags & 1) != 0, (flags & 2) != 0);
            Check(required == (codec == MediaCodec.H264 && flags == 0), "AVC datagram backpressure");
        }
        Check(VideoWriteBarrier.Required(MediaCodec.H264, true, false, 1) &&
              !VideoWriteBarrier.Required(MediaCodec.H264, true, false, 0) &&
              !VideoWriteBarrier.Required(MediaCodec.H264, true, true, 1) &&
              !VideoWriteBarrier.Required(MediaCodec.Hevc, true, false, 1), "candidate AVC key before UDP commit");
        Check(VideoWriteBarrier.SamePath(3, 3, true, true) && VideoWriteBarrier.SamePath(3, 3, false, false) &&
              !VideoWriteBarrier.SamePath(3, 0, true, true) && !VideoWriteBarrier.SamePath(3, 4, true, true) &&
              !VideoWriteBarrier.SamePath(0, 3, true, true) && !VideoWriteBarrier.SamePath(0, 0, false, true) &&
              VideoWriteBarrier.SamePath(0, 0, false, false), "hold only within one live recovery attempt");
        Check(DatagramVideoChannel.KeyWriteLimit(65535, false, false).TotalMilliseconds == 2000 &&
              DatagramVideoChannel.KeyWriteLimit(65536, true, false).TotalMilliseconds == 2000 &&
              DatagramVideoChannel.KeyWriteLimit(65536, false, true).TotalMilliseconds == 2000 &&
              DatagramVideoChannel.KeyWriteLimit(65536, false, false).TotalMilliseconds == 4500,
              "partial key grace only without standby");
        Check(VideoWriteBarrier.CanRestart(false, false, 0) && VideoWriteBarrier.CanRestart(false, false, 2) &&
              !VideoWriteBarrier.CanRestart(true, false, 0) && !VideoWriteBarrier.CanRestart(false, true, 0) &&
              !VideoWriteBarrier.CanRestart(false, false, -1), "bounded deadline recovery after first frame");
        var startup = new VideoWriteBarrier.InitialStandby(7, 100);
        Check(startup.Waiting(100, 7, false, false) && startup.Waiting(10099, 7, false, false) &&
              !startup.Waiting(10100, 7, false, false) && !startup.Waiting(101, 8, false, false) &&
              !startup.Waiting(101, 7, true, false) && !startup.Waiting(101, 7, false, true),
              "bounded first TCP display wait yields to display changes and refresh");
        var pressure = new VideoWriteBarrier();
        Check(pressure.QueueWait(15, 32) == 0 && pressure.QueueWait(16, 32) == 0 &&
              pressure.QueueWait(20, 32) == 19 && pressure.QueueWait(8, 32) == 8,
              "consecutive stalls consume queue capacity only once");
        pressure.Drain(5);
        Check(pressure.QueueWait(12, 32) == 7, "only actual idle time restores capacity");
        pressure.Drain(400);
        Check(pressure.QueueWait(280, 32) == 248 && pressure.QueueWait(5, 16) == 5,
              "long stalls still count and a faster cadence cannot erase a wait");
        var barrier = new VideoWriteBarrier();
        using (new VideoWriteBarrier.Completion(null, 1)) { }
        Check(barrier.Pending(1), "unpaced frame can complete without a signal");
        var writes = new LatestQueue<VideoWriteBarrier.Completion>();
        Check(writes.Write(new(barrier, 1)), "enqueue key");
        var taken = await writes.Read(default);
        barrier.WaitForProgress(1);
        Check(writes.Depth == 0 && barrier.Pending(1), "taking the key is not write completion");
        try
        {
            using var sending = taken;
            throw new IOException("simulated discarded key");
        }
        catch (IOException) { }
        Check(!barrier.Pending(1), "discarded key cannot deadlock capture");
        using (new VideoWriteBarrier.Completion(barrier, 2))
            Check(barrier.Pending(3), "new path can enqueue before previous exit");
        Check(barrier.Pending(3), "old path completion cannot release a new key");
        using (new VideoWriteBarrier.Completion(barrier, 3)) { }
        Check(!barrier.Pending(3), "successful write releases capture");

        foreach (var (name, frames, ms) in new[] { ("A", 0, 0), ("B", 1, 0), ("B2", 2, 0),
            ("E1", 0, 750), ("E2", 0, 500), ("E3", 0, 1500), ("B+E1", 0, 0), ("", 0, 0) })
        {
            Check(BlurExperiment.Select(name, true, 0, 20_000_000, 0, false) == new BlurExperiment(frames, ms), name);
            Check(BlurExperiment.Select(name, false, 0, 20_000_000, 0, false) == default, "detailed only");
            Check(BlurExperiment.Select(name, true, 6, 20_000_000, 0, false) == default, "C exclusion");
            Check(BlurExperiment.Select(name, true, 0, 40_000_000, 0, false) == default, "D exclusion");
            Check(BlurExperiment.Select(name, true, 0, 20_000_000, 0, true) == default, "hybrid exclusion");
        }
        foreach (var mode in new[] { VideoRateControlPreference.ConstrainedVariableBitrate, VideoRateControlPreference.ConstantQuality })
            Check(BlurExperiment.Select("E1", true, 0, 20_000_000, mode, false) == default, "rate fallback");

        foreach (var codec in new[] { MediaCodec.H264, MediaCodec.Hevc, MediaCodec.Av1, MediaCodec.H264444,
            MediaCodec.Hevc444, MediaCodec.DeflateBgra })
        for (int flags = 0; flags < 128; flags++)
        {
            bool Flag(int index) => (flags & (1 << index)) != 0;
            bool candidate = BlurExperiment.Candidate(codec, !Flag(0), Flag(1), Flag(2), Flag(3), Flag(4), Flag(5), Flag(6));
            Check(candidate == (codec is MediaCodec.H264 or MediaCodec.Hevc && flags == 0), "submission guards");
        }

        Check(BlurExperiment.Eligible(true, true, 30, 30), "exact natural key");
        Check(!BlurExperiment.Eligible(true, true, null, 30), "no output");
        Check(!BlurExperiment.Eligible(true, true, 29, 30), "delayed key");
        Check(!BlurExperiment.Eligible(true, false, 30, 30), "prediction");
        Check(BlurExperiment.CanReuse(false, true, 0, 3, 3), "idle");
        Check(!BlurExperiment.CanReuse(true, true, 0, 3, 3), "pointer or new capture cancels");
        Check(!BlurExperiment.CanReuse(false, false, 0, 3, 3), "switch or recovery");
        Check(!BlurExperiment.CanReuse(false, true, 1, 3, 3), "backlog");
        Check(!BlurExperiment.CanReuse(false, true, 0, 2, 3), "send in progress");
        Check(BlurExperiment.CanReuse(false, true, 0, 2, 3, true), "lab: sole key in flight");
        Check(!BlurExperiment.CanReuse(false, true, 0, 1, 3, true), "lab: prior backlog");
        Check(!BlurExperiment.CanReuse(false, true, 1, 2, 3, true), "lab: key still queued");
        Check(!BlurExperiment.CanReuse(false, false, 0, 2, 3, true), "lab: recovery");
        Check(!BlurExperiment.CanReuse(true, true, 0, 2, 3, true), "lab: new capture");
        long source = 3;
        int pending = 2;
        Check(BlurExperiment.Consume(ref source, ref pending) == 3 && pending == 1 && source == 3, "debit before encode");
        Check(BlurExperiment.Consume(ref source, ref pending) == 3 && pending == 0 && source == 0, "no retry");
        pending = 2;
        BlurExperiment.Cancel(ref source, ref pending);
        Check(pending == 2, "ordinary six-frame tail survives");
        source = 5;
        BlurExperiment.Cancel(ref source, ref pending);
        Check(pending == 0 && source == 0, "cancel experimental tail");

        foreach (var (request, set, actual, read, status) in new (uint, int, uint?, int, string)[]
        {
            (0, 0, null, -1, "not_attempted"), (50, -1, 0, 0, "rejected"), (50, 1, 40, 0, "rejected"),
            (50, 0, null, -1, "unknown"), (50, 0, 10, 0, "clamped"), (50, 0, 50, 0, "matched")
        })
        {
            var fields = BlurExperiment.BufferFields(request, set, actual, read);
            Check(fields.Contains($"buffer_status={status}") && fields.Contains($"buffer_read_hr=0x{read:X8}") &&
                (actual.HasValue || fields.Contains("buffer_readback_bytes=unknown")), status);
        }

        List<string> logs = [];
        var window = new KeyFrameWindow(logs.Add);
        window.Begin(1, 1, 1, 100);
        window.Observe(new(0, 3, 19, 7, false), false, 0);
        window.Observe(new(1, 100, null, 20, true), null, 1);
        window.Published(2, false);
        window.Observe(new(2, 7, null, 30, false), false, 2);
        window.Observe(new(3, 4, 0, 8, false), false, 3);
        window.Observe(new(4, 9, 20, 10, false), false, 4);
        window.Observe(new(2_500_002, 1000, 60, 400, false), false, 252);
        Check(logs.Single().Contains("force=unknown timestamp_match=False") &&
            logs[0].Contains("previous_bytes=3 previous_qp=19 key_bytes=100 key_qp=unknown") &&
            logs[0].Contains("first_p_bytes=7 first_p_qp=unknown frames=3 qp_samples=2 qp_mean=10.00 qp_max=20 bytes=20 max_us=30") &&
            logs[0].EndsWith("end=time"), "QP follows output including missing, zero and delayed QP");
        window.Observe(new(3_000_000, 30, 17, 2, true), false, 300);
        window.Observe(new(3_100_000, 30, 20, 3, true), true, 310);
        Check(logs[^1].EndsWith("empty=True end=next_key"), "adjacent keys");
        window.Begin(2, 1, 1, 100);
        Check(logs[^1].EndsWith("end=generation"), "encoder change");
        window.Observe(new(1, 40, 16, 1, true), false, 320);
        for (int i = 1; i <= 16; ++i) window.Observe(new(i + 1, 4, null, 1, false), false, 320 + i);
        Check(logs[^1].Contains("previous_bytes=unknown") && logs[^1].Contains("frames=16 qp_samples=0 qp_mean=unknown") &&
            logs[^1].EndsWith("end=frames"), "bounded window");
        window.Observe(new(20, 4, 14, 2, true), false, 400);
        window.Idle(649);
        Check(logs.Count == 4, "idle threshold");
        window.Idle(650);
        Check(logs[^1].EndsWith("empty=True end=idle"), "idle flush");
        window.Observe(new(21, 4, 14, 2, true), false, 700);
        window.Finish("session");
        Check(logs[^1].EndsWith("end=session"), "session flush");

        window.Observe(new(22, 9, 20, 1, true), false, 710);
        window.Begin(2, 1, 1, 200);
        Check(logs[^1].EndsWith("end=bitrate"), "in-place rate change");
        window.Observe(new(23, 9, 20, 1, true), false, 720);
        window.Begin(2, 1, 2, 200);
        Check(logs[^1].Contains("gap_frames=1 gap_ms=10") && logs[^1].EndsWith("end=generation"), "GOP survives rate change");

        var send = new VideoSendWindow(logs.Add);
        send.Sent(1, 1, "UDP", false, true, 10, 20, 0, 0, 0);
        send.Sent(100, 2, "UDP", false, false, 5, 10, 1, 2, 1);
        send.Sent(101, 3, "UDP", false, false, 6, 11, 0, 0, 0);
        send.Finish(300);
        Check(logs[^2].Contains("encoder_refinement_sent key=1 sequence=2") &&
            logs[^1].Contains("payload_bytes=21 media_bytes=41 max_key_bytes=10 peak_100ms_bytes=30"), "send accounting");

        // Deliver K, lose all data and repair for the cached frame, then deliver a forced recovery.
        var wire = new Queue<ReadOnlyMemory<byte>>();
        int requests = 0;
        var channel = new DatagramVideoChannel(1200, (data, _) =>
        {
            wire.Enqueue(data.ToArray());
            return ValueTask.CompletedTask;
        }, _ => ValueTask.FromResult(wire.Dequeue()), videoGeneration: true,
            missingTailDetected: () => requests++) { KeyFrameRepair = true };
        var frame = new MediaFrame(MediaCodec.H264, 1, 10, 1280, 720, true, false, 0, 0, [], new byte[32000], VideoGeneration: 1);
        await channel.Write(frame, default);
        Check(channel.LastWriteBytes == wire.Sum(p => p.Length), "includes repair");
        Check((await channel.Read(default)).Sequence == 1, "deliver key");
        wire.Clear();
        await channel.Write(frame with { Sequence = 2, KeyFrame = false }, default);
        wire.Clear();
        await channel.SendHeartbeat(default);
        await channel.SendHeartbeat(default);
        await channel.Write(frame with { Sequence = 3, Timestamp100Ns = 30 }, default);
        Check((await channel.Read(default)).Sequence == 3 && requests == 1, "bounded tail recovery");
        bool forced = BlurExperiment.Candidate(MediaCodec.H264, true, requests != 0, true, false, false, false, false);
        Check(!BlurExperiment.Eligible(forced, true, 30, 30), "no recovery loop");
        var initial = new VideoSettings(60, 20_000_000, 1);
        var profile = new VideoProfile(RateControl: VideoRateControlPreference.ConstantBitrate);
        Check(BlurPresentationTrace.Request("C", initial, profile) == (initial, profile with { GopSeconds = 6 }), "C only GOP");
        Check(BlurPresentationTrace.Request("D", initial, profile) == (initial with { Bitrate = 40_000_000 }, profile), "D only rate");
        Check(BlurPresentationTrace.Request("D", initial, profile with { GopSeconds = 2 }).Settings == initial, "custom GOP");
        Check(BlurPresentationTrace.Request("A", initial, profile) == (initial, profile), "default after C/D");
        var trace = new BlurPresentationTrace("A", logs.Add);
        for (int i = 1; i <= 33; ++i) trace.Presented(frame with { Sequence = i }, i, 0);
        trace.Presented(frame with { Sequence = 34 }, 34, 1);
        trace.Flush();
        Check(logs[^3].Contains("samples=1@0,2@") && logs[^3].Contains(",32@") &&
            logs[^2].Contains("samples=33@") && logs[^1].Contains("revision=1") && logs[^1].Contains("samples=34@"), "bounded presentation batches");
        var sourceChart = new PeriodicBlurChart(false);
        var oracle = new PeriodicBlurChart(true);
        var pixels = new int[PeriodicBlurChart.CropWidth * PeriodicBlurChart.CropHeight];
        foreach (int step in new[] { 1, 180, 360, 682, 2048, 65535 })
        {
            byte[] bgra = sourceChart.Frame(step);
            for (int y = 0; y < PeriodicBlurChart.CropHeight; ++y)
                Buffer.BlockCopy(bgra, y * PeriodicBlurChart.Width * 4, pixels,
                    y * PeriodicBlurChart.CropWidth * 4, PeriodicBlurChart.CropWidth * 4);
            Check(oracle.Measure(pixels, out int a, out int b, out int c, out int d) == step &&
                (a | b | c | d) == 0, "lossless chart including wrap");
            Array.Fill(pixels, 0x808080, 16 * PeriodicBlurChart.CropWidth, pixels.Length - 16 * PeriodicBlurChart.CropWidth);
            Check(oracle.Measure(pixels, out a, out b, out c, out d) == step &&
                a > 0 && b > 0 && c > 0 && d > 0, "lost contrast");
            pixels[5 + 8 * PeriodicBlurChart.CropWidth] = pixels[165 + 8 * PeriodicBlurChart.CropWidth];
            Check(oracle.Measure(pixels, out _, out _, out _, out _) < 0, "bad inverse marker");
        }
        return count;
    }
}
