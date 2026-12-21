using System.Buffers.Binary;
using System.Text.Json;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

// Opaque numbered access units. Admission is a continuity proxy, never a display timestamp.
internal static partial class VideoImpairmentReplay
{
    private const int Budget = 1200;
    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1_000_000;
        public override long GetTimestamp() => Now;
        private Alarm? _alarm;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (_alarm != null || period != Timeout.InfiniteTimeSpan) throw new IOException("Expected one deadline");
            return _alarm = new Alarm(this, Now + dueTime.Ticks / 10, () => callback(state));
        }
        public void Advance(long until, CancellationToken ct)
        {
            if (_alarm is { } timer && timer.At <= until)
            {
                Now = timer.At;
                timer.Fire();
                ct.ThrowIfCancellationRequested();
                throw new IOException("Deadline did not cancel the active receive");
            }
            if (until < Now) throw new IOException("Replay time moved backwards");
            Now = until;
        }
        private sealed class Alarm(Clock clock, long at, Action fire) : ITimer
        {
            public long At => at;
            public void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => clock._alarm = null;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    private sealed record Packet(long Sequence, int Index, bool Parity, byte[] Bytes, long Sent, long? Arrival, bool Duplicate = false);
    private sealed record Scenario(string Name, int Fps = 30, int Mbps = 5, int Seed = 71, int Seconds = 1,
        bool Single = false, bool Independent = false, MediaCodec Codec = MediaCodec.H264, int Window = 0,
        int? Protection = null);
    private sealed record Result(Scenario Source, long Bytes, long KeyPayload, long PredictedPayload, long ParityBytes,
        long Peak100Ms, long Peak1s, int Lost, long Repairs, long Discarded, int Delivered, int Admitted,
        double Fps, int Missing, int Requests, int Episodes, double[] RecoveryMs, bool Unrecovered,
        int Samples, double P50Ms, double P95Ms, double P99Ms, double MaxMs,
        double Over100PerMinute, double Over250PerMinute, double Over500PerMinute, double FreezePercent,
        double? FirstMs, double MaxTransitMs, int PeakDepth, int Holds, int Salvaged, double LongestHoldMs,
        int ParityLost, int PredictionRepaired, int RepairAdmitted);

    private static async Task<Result> Measure(Scenario s, TextWriter? trace = null, Action<string>? diagnostic = null)
    {
        var clock = new Clock();
        var random = new Random(s.Seed);
        var parityRandom = new Random(s.Seed + 10000);
        var protectedFrames = new Dictionary<long, (byte[] Parity, long At)>();
        var repaired = new HashSet<long>();
        int parityLost = 0, repairAdmitted = 0;
        var continuity = new VideoContinuity();
        var recovery = new KeyFrameRecovery(clock);
        var incoming = new Queue<Packet>();
        var outgoing = new List<Packet>();
        var expected = new Dictionary<long, MediaFrame>();
        var intervals = new List<double>();
        var recoveries = new List<double>();
        var peaks = new long[s.Seconds * 10];
        long bytes = 0, keys = 0, predicted = 0, parity = 0, sent = 0, previous = 0;
        long? gap = null, first = null;
        int loss = 0, burst = 0, requests = 0, admitted = 0, depth = 0;
        double maxTransit = 0;
        var writer = new DatagramVideoChannel(Budget, (memory, _) =>
        {
            var data = memory.Span;
            long sequence = BinaryPrimitives.ReadInt64LittleEndian(data[4..]);
            int index = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
            bool repair = data[2] == (byte)'X';
            if (repair) parity += data.Length;
            bytes += data.Length;
            sent += (data.Length * 8 + s.Mbps - 1) / s.Mbps;
            peaks[sent / 100_000] += data.Length;
            outgoing.Add(new(sequence, index, repair, data.ToArray(), sent, sent));
            return ValueTask.CompletedTask;
        }, _ => throw new InvalidOperationException()) { KeyFrameRepair = true };
        DatagramVideoChannel? reader = null;
        reader = new DatagramVideoChannel(Budget, (_, _) => throw new InvalidOperationException(), ct =>
        {
            depth = Math.Max(depth, reader!.ReadStatistics().ReassemblyDepth);
            ct.ThrowIfCancellationRequested();
            if (!incoming.TryPeek(out var packet))
            {
                clock.Advance((clock.Now / 1_000_000 + 1) * 1_000_000, ct);
                throw new EndOfStreamException();
            }
            clock.Advance(packet.Arrival!.Value, ct);
            incoming.Dequeue();
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(packet.Bytes);
        }, true, true, clock, recoveryDiagnostic: diagnostic)
        {
            KeyFrameRepair = true,
            ReorderBudget = s.Window == 0 ? null : _ => Math.Min(s.Window, 500 / s.Fps)
        };

        // Generate a second at a time to keep packet memory bounded. Each starts with an independent frame.
        for (int second = 0; second < s.Seconds; second++)
        {
            outgoing.Clear();
            protectedFrames.Clear();
            expected.Clear();
            for (int i = 0; i < s.Fps; i++)
            {
                long sequence = second * s.Fps + i + 1;
                long source = second * 1_000_000L + i * 1_000_000L / s.Fps;
                bool key = i == 0 || i == s.Fps / 2 || (s.Independent && i == 2);
                int size = key ? 20_000 : s.Single && i == 2 ? 300 : 4800;
                if (!key && s.Protection is int percent) size = Payload(i, percent);
                if (key) keys += size; else predicted += size;
                var data = new byte[size];
                Array.Fill(data, (byte)sequence);
                BinaryPrimitives.WriteInt64LittleEndian(data, sequence);
                var frame = new MediaFrame(s.Codec, sequence, source * 10, 1280, 720, key, true,
                    0, 0, [1, 2], data, 1, 1);
                expected.Add(sequence, frame);
                sent = Math.Max(sent, source);
                int start = outgoing.Count;
                await writer.Write(frame, default);
                if (s.Protection is int budget && Protect(i, budget))
                {
                    var parts = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(outgoing)[start..];
                    if (parts.Length != 5 || key) throw new IOException("Changed fragment layout");
                    sent += Budget * 8 / s.Mbps;
                    peaks[sent / 100_000] += Budget;
                    bytes += Budget;
                    parity += Budget;
                    protectedFrames.Add(sequence, (EncodeParity(parts), sent));
                }
            }

            long target = second * s.Fps + 2;
            long successor = outgoing.Last(p => p.Sequence == target + 1 && !p.Parity).Sent;
            var events = new List<Packet>();
            int perThousand = s.Name switch { "random05" => 5, "random1" or "mixed" => 10, "random3" => 30, _ => 0 };
            foreach (var p in outgoing)
            {
                bool tail = p.Sequence == target && p.Index == 4;
                long? arrival = p.Sent;
                if (s.Name.StartsWith("late-") && tail && second % 3 == 0)
                    arrival = successor + 1000L * int.Parse(s.Name[5..]);
                if (s.Name == "duplicate") events.Add(p with { Duplicate = true });
                if (s.Name == "burst" && burst == 0 && random.Next(350) == 0) burst = random.Next(2, 6);
                if (s.Name == "mixed" && tail && second % 3 == 0) arrival = successor + 4000;
                if (s.Name == "parity-late" && p.Sequence == 1 && p.Parity) arrival += 2000;
                if (burst > 0 || (perThousand > 0 && random.Next(1000) < perThousand) ||
                    (s.Name == "outage" && p.Sent % 1_000_000 is >= 100_000 and < 350_000) ||
                    (s.Name == "missing" && tail) || (s.Name == "header" && p.Sequence == target && p.Index == 0) ||
                    (s.Name == "last" && p.Sequence == s.Fps && p.Index == 4) ||
                    (p.Sequence == 1 && !p.Parity && s.Name switch
                    {
                        "parity-late" => p.Index == 2,
                        "same" => p.Index is 1 or 2,
                        "striped" => p.Index is 1 or 9,
                        _ => false
                    }))
                {
                    if (burst > 0) burst--;
                    arrival = null;
                    loss++;
                }
                events.Add(p with { Arrival = arrival });
            }
            foreach (var (sequence, repair) in protectedFrames)
            {
                if (parityRandom.Next(1000) < perThousand) { parityLost++; continue; }
                if (Recover(repair.Parity, events.Where(p => p.Sequence == sequence), repair.At) is { } restored)
                {
                    repaired.Add(sequence);
                    events.Add(restored);
                }
            }
            foreach (var p in events.OrderBy(p => p.Arrival))
            {
                trace?.WriteLine(JsonSerializer.Serialize(new { p.Sequence, p.Index, p.Parity, p.Sent, p.Arrival, p.Duplicate, p.Bytes.Length }));
                if (p.Arrival.HasValue) incoming.Enqueue(p);
            }
            while (true)
            {
                MediaFrame frame;
                try { frame = await reader.Read(default); }
                catch (EndOfStreamException) { break; }
                var original = expected[frame.Sequence];
                if (frame with { Data = original.Data, Metadata = original.Metadata } != original ||
                    !frame.Data.AsSpan().SequenceEqual(original.Data) || !frame.Metadata.AsSpan().SequenceEqual(original.Metadata))
                    throw new IOException("Reassembly changed the access unit");
                depth = Math.Max(depth, reader.ReadStatistics().ReassemblyDepth);
                bool accepted = continuity.Accept(frame);
                trace?.WriteLine(JsonSerializer.Serialize(new { frame.Sequence, clock.Now, accepted }));
                if (!accepted)
                {
                    gap ??= clock.Now;
                    if (recovery.TryRequest()) requests++;
                    continue;
                }
                if (gap.HasValue) recoveries.Add((clock.Now - gap.Value) / 1000d);
                recovery.Reset();
                gap = null;
                first ??= clock.Now;
                admitted++;
                if (repaired.Contains(frame.Sequence)) repairAdmitted++;
                maxTransit = Math.Max(maxTransit, (clock.Now - frame.Timestamp100Ns / 10) / 1000d);
                intervals.Add((clock.Now - previous) / 1000d);
                previous = clock.Now;
            }
        }
        intervals.Add((s.Seconds * 1_000_000L - previous) / 1000d);
        intervals.Sort();
        double P(double q) => intervals[(int)Math.Ceiling(q * intervals.Count) - 1];
        double Rate(int threshold) => intervals.Count(x => x > threshold) * 60d / s.Seconds;
        var stats = reader.ReadStatistics();
        return new(s, bytes, keys, predicted, parity, peaks.Max(), peaks.Chunk(10).Max(x => x.Sum()), loss,
            reader.RepairedFragments, stats.DiscardedAssemblies, (int)stats.DeliveredFrames, admitted,
            (double)admitted / s.Seconds, s.Seconds * s.Fps - admitted, requests, recoveries.Count + (gap.HasValue ? 1 : 0),
            recoveries.ToArray(), gap.HasValue, intervals.Count, P(.5), P(.95), P(.99), intervals[^1],
            Rate(100), Rate(250), Rate(500), intervals.Sum(x => Math.Max(0, x - 100)) / (10 * s.Seconds),
            first / 1000d, maxTransit, depth, reader.Holds, reader.Salvaged, reader.LongestHoldMs,
            parityLost, repaired.Count, repairAdmitted);
    }

    internal static async Task<int> Check()
    {
        int checks = 0;
        void Expect(bool condition)
        {
            if (!condition) throw new IOException($"Video replay check {checks + 1} failed");
            checks++;
        }
        foreach (bool single in new[] { false, true })
        foreach (int delay in new[] { 2, 5, 10, 25, 80 })
        {
            var s = new Scenario($"late-{delay}", Single: single);
            var baseline = await Measure(s);
            Expect(baseline is { Delivered: 29, Admitted: 16, Episodes: 1, Discarded: 1, Requests: 3 });
            Expect((await Measure(s with { Independent = true })) is { Delivered: 29, Admitted: 29, Episodes: 0 });
        }
        foreach (string name in new[] { "clean", "duplicate", "striped", "parity-late" })
            Expect((await Measure(new(name))) is { Admitted: 30, Episodes: 0, Lost: var lost, Repairs: var repaired } && lost == repaired);
        foreach (string name in new[] { "missing", "header", "same", "outage" })
            Expect((await Measure(new(name))) is { Episodes: 1, Missing: > 0, Unrecovered: false });
        Expect((await Measure(new("last"))) is { Admitted: 29, Missing: 1 });
        var log = new List<string>();
        await Measure(new("late-5"), diagnostic: log.Add);
        Expect(log.Count(line => line.Contains("all_missing_seen=True delay_ms=5.000")) == 1);
        log.Clear();
        await Measure(new("missing", Seconds: 15), diagnostic: log.Add);
        Expect(log.Count(line => line.Contains("late_coverage=unknown")) == 12 &&
            !log.Any(line => line.Contains("all_missing_seen=True")));
        Expect((await Measure(new("clean", Fps: 60))) is { Admitted: 60, PeakDepth: 1 });
        Expect(JsonSerializer.Serialize(await Measure(new("mixed"))) == JsonSerializer.Serialize(await Measure(new("mixed"))));
        foreach (var codec in new[] { MediaCodec.H264, MediaCodec.Hevc, MediaCodec.Av1 })
        foreach (bool single in new[] { false, true })
        {
            foreach (int window in new[] { 2, 5, 10 })
            foreach (int delay in new[] { 2, 5, 10, 25, 80 })
            {
                var result = await Measure(new($"late-{delay}", Single: single, Codec: codec, Window: window));
                Expect(result.Holds == 1 && result.LongestHoldMs == Math.Min(window, delay) &&
                    result.Admitted == (delay < window ? 30 : 16) && result.PeakDepth <= 2 &&
                    result.Episodes == (delay < window ? 0 : 1));
            }
            Expect((await Measure(new("late-2", Single: single, Independent: true, Codec: codec, Window: 10))) is
                { Episodes: 0, Admitted: 29, PeakDepth: <= 2 });
        }
        Expect((await Measure(new("header", Window: 10, Single: true))) is { Episodes: 1, PeakDepth: 1 });
        Expect((await Measure(new("missing", Window: 10))) is { Episodes: 1, PeakDepth: 2, LongestHoldMs: 10 });
        Expect((await Measure(new("clean", Window: 10))) is { Holds: 0, Admitted: 30 });
        Expect((await Measure(new("clean", Fps: 60, Window: 10))) is { Holds: 0, Admitted: 60 });
        Expect((await Measure(new("late-9", Fps: 60, Mbps: 20, Window: 10))).Episodes == 1);
        return checks + await CheckDeadlines();
    }

    internal static async Task Run(string[] options)
    {
        int window = options is ["--window", "0" or "2" or "5" or "10", ..] ? int.Parse(options[1]) : 0;
        if (window != 0 || options is ["--window", "0", ..]) options = options[2..];
        if (options is ["--trace", var profile])
        {
            Console.WriteLine(JsonSerializer.Serialize(await Measure(new(profile, Window: window), Console.Out)));
            return;
        }
        if (options.Length != 0) throw new ArgumentException("Expected [--trace PROFILE]");
        await Check();
        foreach (int seed in new[] { 71, 72, 73 })
        foreach (int mbps in new[] { 5, 20 })
        foreach (string profileName in new[] { "clean", "random05", "random1", "random3", "burst", "mixed", "outage",
                     "late-2", "late-5", "late-10", "late-25", "late-80" })
            Console.WriteLine(JsonSerializer.Serialize(await Measure(new(profileName, Mbps: mbps, Seed: seed, Seconds: 90, Window: window))));
    }
}
