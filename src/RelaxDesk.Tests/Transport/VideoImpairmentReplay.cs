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
    }

    private sealed record Packet(long Sequence, int Index, bool Parity, byte[] Bytes, long Sent, long? Arrival, bool Duplicate = false);
    private sealed record Scenario(string Name, int Fps = 30, int Mbps = 5, int Seed = 71, int Seconds = 1,
        bool Single = false, bool Independent = false, MediaCodec Codec = MediaCodec.H264);
    private sealed record Result(Scenario Source, long Bytes, long KeyPayload, long PredictedPayload, long ParityBytes,
        long Peak100Ms, long Peak1s, int Lost, long Repairs, long Discarded, int Delivered, int Admitted,
        double Fps, int Missing, int Requests, int Episodes, double[] RecoveryMs, bool Unrecovered,
        int Samples, double P50Ms, double P95Ms, double P99Ms, double MaxMs,
        double Over100PerMinute, double Over250PerMinute, double Over500PerMinute, double FreezePercent,
        double? FirstMs, double MaxTransitMs, int PeakDepth);

    private static async Task<Result> Measure(Scenario s, TextWriter? trace = null, Action<string>? diagnostic = null)
    {
        var clock = new Clock();
        var random = new Random(s.Seed);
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
            if (!incoming.TryDequeue(out var packet)) throw new EndOfStreamException();
            clock.Now = packet.Arrival!.Value;
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(packet.Bytes);
        }, true, true, clock, recoveryDiagnostic: diagnostic) { KeyFrameRepair = true };

        // Generate a second at a time to keep packet memory bounded. Each starts with an independent frame.
        for (int second = 0; second < s.Seconds; second++)
        {
            outgoing.Clear();
            expected.Clear();
            for (int i = 0; i < s.Fps; i++)
            {
                long sequence = second * s.Fps + i + 1;
                long source = second * 1_000_000L + i * 1_000_000L / s.Fps;
                bool key = i == 0 || i == s.Fps / 2 || (s.Independent && i == 2);
                int size = key ? 20_000 : s.Single && i == 2 ? 300 : 4800;
                if (key) keys += size; else predicted += size;
                var data = new byte[size];
                Array.Fill(data, (byte)sequence);
                BinaryPrimitives.WriteInt64LittleEndian(data, sequence);
                var frame = new MediaFrame(s.Codec, sequence, source * 10, 1280, 720, key, true,
                    0, 0, [1, 2], data, 1, 1);
                expected.Add(sequence, frame);
                sent = Math.Max(sent, source);
                await writer.Write(frame, default);
            }

            long target = second * s.Fps + 2;
            long successor = outgoing.Last(p => p.Sequence == target + 1 && !p.Parity).Sent;
            var events = new List<Packet>();
            foreach (var p in outgoing)
            {
                bool tail = p.Sequence == target && p.Index == 4;
                long? arrival = p.Sent;
                if (s.Name.StartsWith("late-") && tail && second % 3 == 0)
                    arrival = successor + 1000L * int.Parse(s.Name[5..]);
                if (s.Name == "duplicate") events.Add(p with { Duplicate = true });
                if (s.Name == "burst" && burst == 0 && random.Next(350) == 0) burst = random.Next(2, 6);
                int perThousand = s.Name switch { "random05" => 5, "random1" or "mixed" => 10, "random3" => 30, _ => 0 };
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
            first / 1000d, maxTransit, depth);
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
        return checks;
    }

    internal static async Task Run(string[] options)
    {
        if (options is ["--trace", var profile])
        {
            Console.WriteLine(JsonSerializer.Serialize(await Measure(new(profile), Console.Out)));
            return;
        }
        if (options.Length != 0) throw new ArgumentException("Expected [--trace PROFILE]");
        await Check();
        foreach (int seed in new[] { 71, 72, 73 })
        foreach (int mbps in new[] { 5, 20 })
        foreach (string profileName in new[] { "clean", "random05", "random1", "random3", "burst", "mixed", "outage",
                     "late-2", "late-5", "late-10", "late-25", "late-80" })
            Console.WriteLine(JsonSerializer.Serialize(await Measure(new(profileName, Mbps: mbps, Seed: seed, Seconds: 90))));
    }
}
