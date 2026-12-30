using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

internal static class DatagramVideoChecks
{
    public static async Task MeasureLossModel()
    {
        Console.WriteLine("Budget | Frame KiB | Fragments | Parity byte cost | No FEC (0.1% / 1%) | One parity (0.1% / 1%)");
        foreach (int budget in new[] { 900, QuicMediaAttachment.MaxDatagramBytes })
        {
            foreach (int frameKiB in new[] { 8, 64, 256 })
            {
                int fragments = 0, bytes = 0, largest = 0;
                var channel = new DatagramVideoChannel(budget, (fragment, _) =>
                {
                    fragments++;
                    bytes += fragment.Length;
                    largest = Math.Max(largest, fragment.Length);
                    return ValueTask.CompletedTask;
                }, _ => throw new InvalidOperationException("Sender does not receive video"), videoGeneration: true);
                await channel.Write(new MediaFrame(MediaCodec.H264, 1, 50, 1280, 720, true, false,
                    0, 0, [], new byte[frameKiB * 1024], VideoGeneration: 2), CancellationToken.None);

                static double Complete(int data, double loss) => Math.Pow(1 - loss, data);
                // All data arrives, or exactly one data datagram is lost and parity arrives.
                static double Recoverable(int data, double loss) => Complete(data, loss) * (1 + data * loss);
                Console.WriteLine(FormattableString.Invariant(
                    $"{budget} | {frameKiB} | {fragments} | {(double)largest / bytes:P2} | {Complete(fragments, .001):P2} / {Complete(fragments, .01):P2} | {Recoverable(fragments, .001):P2} / {Recoverable(fragments, .01):P2}"));
            }
        }
    }

    public static async Task<int> VerifySliceLoss()
    {
        var packets = new List<ReadOnlyMemory<byte>>();
        var channel = new DatagramVideoChannel(1200,
            (data, _) => { packets.Add(data.ToArray()); return ValueTask.CompletedTask; },
            _ => throw new InvalidOperationException("Sender does not receive video"), videoGeneration: true);
        // Four recognizable NAL units. The transport intentionally treats their contents as opaque.
        byte[] payload = new byte[4 * 1600];
        Array.Fill(payload, (byte)0x55);
        for (int slice = 0; slice < 4; slice++)
            new byte[] { 0, 0, 1, 0x65 }.CopyTo(payload, slice * 1600);
        var frame = new MediaFrame(MediaCodec.H264, 1, 50, 1280, 720, true, false,
            0, 0, [], payload, VideoGeneration: 2);
        await channel.Write(frame, CancellationToken.None);
        var firstPacketCount = packets.Count;
        if (firstPacketCount < 4) throw new IOException("Slice fixture needs multiple datagrams");
        packets.RemoveAt(1);
        await channel.Write(frame with { Sequence = 2 }, CancellationToken.None);
        var queued = new Queue<ReadOnlyMemory<byte>>(packets);
        var receiver = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
            _ => ValueTask.FromResult(queued.Dequeue()), videoGeneration: true);
        var received = await receiver.Read(CancellationToken.None);
        if (received.Sequence != 2 || !received.Data.SequenceEqual(payload) || queued.Count != 0)
            throw new IOException("Expected only the complete access unit after one lost datagram");
        Console.WriteLine("PASS multi-slice payload with one lost datagram is discarded as a whole frame");
        return 2;
    }

    private sealed class TestClock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    public static async Task<int> Run(bool includeSockets)
    {
        List<byte[]> packets = [];
        Queue<ReadOnlyMemory<byte>> incoming = new();
        var clock = new TestClock();
        var channel = new DatagramVideoChannel(1200,
            (data, _) => { packets.Add(data.ToArray()); return ValueTask.CompletedTask; },
            _ => ValueTask.FromResult(incoming.Dequeue()), videoGeneration: true, clock: clock);
        var frame = new MediaFrame(MediaCodec.H264, 1, 50, 1280, 720, true, true,
            20, 30, [1, 2], Enumerable.Range(0, 5000).Select(value => (byte)value).ToArray(), VideoGeneration: 2);
        await channel.Write(frame, CancellationToken.None);
        int count = 0;
        void Check(bool result)
        {
            if (!result) throw new IOException($"Datagram video check {count + 1} failed");
            count++;
        }
        Check(packets.Count == 5 && packets.All(packet => packet.Length <= 1200));
        {
            var progressClock = new TestClock();
            var parts = new List<byte[]>();
            var sender = new DatagramVideoChannel(1200, (data, _) =>
            {
                parts.Add(data.ToArray());
                return ValueTask.CompletedTask;
            }, _ => throw new NotSupportedException(), videoGeneration: true);
            var large = frame with { Data = new byte[192 * 1024] };
            await sender.Write(large, CancellationToken.None);
            DatagramVideoChannel receiver = null!;
            IEnumerable<ReadOnlyMemory<byte>> SendParts()
            {
                yield return parts[1];
                Check(!receiver.ReceivingAvcKey); // No header yet.
                yield return parts[0];
                Check(!receiver.ReceivingAvcKey);
                for (int i = 2; i < 64; ++i) yield return parts[i];
                Check(receiver.ReceivingAvcKey);
                progressClock.Now = 100;
                yield return parts[1]; // Duplicate cannot renew progress.
                Check(!receiver.ReceivingAvcKey);
                for (int i = 2; i < 8; ++i)
                {
                    progressClock.Now = i * 80;
                    yield return parts[i + 62];
                    Check(receiver.ReceivingAvcKey);
                }
                yield return parts[134]; // A complete stripe beyond the gap.
                Check(!receiver.ReceivingAvcKey);
                yield return parts[70];
                Check(receiver.ReceivingAvcKey);
                progressClock.Now = 600;
                Check(!receiver.ReceivingAvcKey);
                for (int i = 71; i < parts.Count; ++i)
                    if (i != 134) yield return parts[i];
            }
            using var wire = SendParts().GetEnumerator();
            receiver = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                _ => wire.MoveNext() ? ValueTask.FromResult(wire.Current) : throw new EndOfStreamException(),
                videoGeneration: true, clock: progressClock) { TrackAvcKeyProgress = true };
            Check((await receiver.Read(CancellationToken.None)).Sequence == 1 && !receiver.ReceivingAvcKey);
        }
        {
            var lanClock = new TestClock();
            int reductions = 0, advanceOnLast = 0;
            var wire = new Queue<ReadOnlyMemory<byte>>();
            var lan = new DatagramVideoChannel(1200, (bytes, _) =>
            {
                wire.Enqueue(bytes.ToArray());
                return ValueTask.CompletedTask;
            }, _ =>
            {
                if (wire.Count == 1) lanClock.Now += advanceOnLast;
                return ValueTask.FromResult(wire.Dequeue());
            }, videoGeneration: true, clock: lanClock)
            { LargeFrameLost = () => reductions++ };
            async Task Lose(long sequence, long ms, bool key, int lost, bool header = false, int age = 0)
            {
                lanClock.Now = ms;
                advanceOnLast = age;
                await lan.Write(frame with { Sequence = sequence, KeyFrame = key, Data = new byte[112500] }, default);
                int n = wire.Count;
                for (int i = 0; i < n; i++)
                {
                    var bytes = wire.Dequeue();
                    if (header ? i >= lost : i < n - lost) wire.Enqueue(bytes);
                }
                await lan.Write(frame with { Sequence = sequence + 1, Data = new byte[128] }, default);
                Check((await lan.Read(default)).Sequence == sequence + 1);
            }
            await Lose(1, 0, false, 1);
            await Lose(3, 4000, false, 1);
            Check(reductions == 0);
            await Lose(5, 4500, false, 1);
            Check(reductions == 1);
            await Lose(7, 8000, true, 1);
            await Lose(9, 12000, false, 2);
            Check(reductions == 3);
            // Two isolated missing headers, 2240 ms apart, on a direct tablet session.
            await Lose(11, 15000, false, 1, header: true, age: 117);
            await Lose(13, 17240, false, 1, header: true, age: 135);
            Check(reductions == 3);
            await Lose(15, 17500, false, 1, header: true);
            Check(reductions == 4);
            await Lose(17, 20000, false, 1, age: 200);
            Check(reductions == 4);
            await Lose(19, 23000, false, 1, header: true, age: 350);
            Check(reductions == 5);
        }
        foreach (var codec in new[] { MediaCodec.H264, MediaCodec.Hevc })
        {
            List<byte[]> wire = [];
            var key = frame with { Codec = codec, Data = Enumerable.Range(0, 20201).Select(i => (byte)(i * 17)).ToArray() };
            var sender = new DatagramVideoChannel(1200, (bytes, _) =>
            {
                wire.Add(bytes.ToArray());
                return ValueTask.CompletedTask;
            }, _ => throw new InvalidOperationException(), videoGeneration: true) { KeyFrameRepair = true };
            await sender.Write(key, CancellationToken.None);
            Check(wire.Count == 21 && wire.All(bytes => bytes.Length <= 1200));
            foreach (bool reverse in new[] { false, true })
            {
                var surviving = wire.Skip(3);
                var repair = new Queue<byte[]>((reverse ? surviving.Reverse() : surviving).SelectMany(p => new[] { p, p }));
                var diagnostics = new List<string>();
                var reader = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                    _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(repair.Dequeue()), videoGeneration: true,
                    recoveryDiagnostic: diagnostics.Add) { KeyFrameRepair = true };
                var repaired = await reader.Read(CancellationToken.None);
                Check(diagnostics.Count(line => line == $"quic_video_reassembled frame={key.Sequence} repaired=3 fragments=18") == 1);
                Check(reader.RepairedFragments == 3 && repaired.Data.SequenceEqual(key.Data) &&
                    repaired.Metadata.SequenceEqual(key.Metadata) && repaired.Codec == codec);
            }
            var originalWire = wire.ToArray();
            wire.Clear();
            var large = key with { Data = Enumerable.Range(0, 119000).Select(i => (byte)(i * 37)).ToArray() };
            await sender.Write(large, default);
            foreach (int lostAt in new[] { 0, 13, 56, 64 })
            {
                var burst = new Queue<byte[]>(wire.Where((_, i) => i < lostAt || i >= lostAt + 8));
                var receiver = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                    _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(burst.Dequeue()), videoGeneration: true) { KeyFrameRepair = true };
                var restored = await receiver.Read(default);
                Check(restored.Data.SequenceEqual(large.Data) && restored.Metadata.SequenceEqual(large.Metadata));
            }
            wire.Clear();
            wire.AddRange(originalWire);
            // Two missing fragments in the same XOR group still require a new frame.
            var loss = new Queue<byte[]>(wire.Where((_, i) => i != 0 && i != 3));
            wire.Clear();
            await sender.Write(key with { Sequence = 2, KeyFrame = false }, CancellationToken.None);
            Check(wire.Count == 18);
            foreach (var p in wire) loss.Enqueue(p);
            var incomplete = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(loss.Dequeue()), videoGeneration: true) { KeyFrameRepair = true };
            Check((await incomplete.Read(CancellationToken.None)).Sequence == 2);

            var predictive = key with { Sequence = 2, KeyFrame = false, Data = key.Data[..5000] };
            wire.Clear();
            await sender.Write(predictive, default);
            Check(wire.Count == 5 && sender.PredictionParityBytes == 0);
            var experimental = new DatagramVideoChannel(1200, (bytes, _) =>
            {
                wire.Add(bytes.ToArray());
                return ValueTask.CompletedTask;
            }, _ => throw new InvalidOperationException(), videoGeneration: true)
            { KeyFrameRepair = true, PredictionRepair = true };
            await experimental.Write(key, default);
            wire.Clear();
            await experimental.Write(predictive, default);
            Check(wire.Count == 6 && experimental.PredictionParityBytes == 1200);
            var protectedFrame = wire.ToArray();
            wire.Clear();
            await experimental.Write(key with { Sequence = 3 }, default);
            foreach (var (enabled, omitted, expected) in new[]
                     { (true, 0, 2), (true, 4, 2), (true, -1, 3), (false, 0, 3) })
            {
                var packetsLeft = protectedFrame.Where((_, i) => omitted < 0 ? i >= 2 : i != omitted);
                var input = new Queue<byte[]>(packetsLeft.Reverse().Concat(wire));
                var rx = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                    _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(input.Dequeue()), videoGeneration: true)
                    { KeyFrameRepair = true, PredictionRepair = enabled };
                var output = await rx.Read(default);
                Check(output.Sequence == expected && output.Data.SequenceEqual(expected == 2 ? predictive.Data : key.Data));
                Check(rx.RepairedPredictions == (expected == 2 ? 1 : 0));
            }
            for (int i = 1; i <= 100; i++)
            {
                wire.Clear();
                await experimental.Write(predictive with { Sequence = 3 + i }, default);
                Check(experimental.PredictionParityBytes * 94 <= (2 * key.Data.Length + (i + 1) * predictive.Data.Length) * 6);
            }
            foreach (int fragmentCount in new[] { 4, 5, 8, 15, 16 })
            {
                var striped = new DatagramVideoChannel(1200, (bytes, _) =>
                {
                    wire.Add(bytes.ToArray());
                    return ValueTask.CompletedTask;
                }, _ => throw new InvalidOperationException(), videoGeneration: true)
                { KeyFrameRepair = true, PredictionRepair = true, StripedRepair = true };
                await striped.Write(large, default);
                wire.Clear();
                var data = predictive with { Data = key.Data[..(fragmentCount * 1180 - 250)] };
                await striped.Write(data, default);
                Check(wire.Count == fragmentCount + 2 && striped.PredictionParityBytes == 2400);
                foreach (bool reverse in new[] { false, true })
                for (int at = 0; at < fragmentCount + 1; at++)
                {
                    var surviving = wire.Where((_, i) => i < at || i > at + 1);
                    var input = new Queue<byte[]>((reverse ? surviving.Reverse() : surviving).SelectMany(p => new[] { p, p }));
                    var rx = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                        _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(input.Dequeue()), videoGeneration: true)
                        { KeyFrameRepair = true, PredictionRepair = true, StripedRepair = true };
                    var restored = await rx.Read(default);
                    Check(restored.Sequence == 2 && restored.Data.SequenceEqual(data.Data) &&
                        restored.Metadata.SequenceEqual(data.Metadata) && rx.RepairedPairs == (at < fragmentCount - 1 ? 1 : 0));
                }
                var stripeWire = wire.ToArray();
                wire.Clear();
                await sender.Write(key with { Sequence = 3 }, default);
                foreach (bool enabled in new[] { false, true })
                {
                    // Supply a newer key so an unnegotiated or unrecoverable stripe cannot stall the reader.
                    var input = new Queue<byte[]>(stripeWire.Where((_, i) => !enabled || i != 0 && i != 2).Concat(wire));
                    var rx = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                        _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(input.Dequeue()), videoGeneration: true)
                        { KeyFrameRepair = true, PredictionRepair = true, StripedRepair = enabled };
                    Check((await rx.Read(default)).Sequence == 3);
                }
            }
        }
        // Exact wire charges, including parity headers, stay inside each
        // reservation at both MTUs, even across very large and tiny frames.
        foreach (int budget in new[] { 3, 6 })
        foreach (int mtu in new[] { 900, 1200 })
        {
            long payload = 0, parityBytes = 0;
            int parityPackets = 0;
            var tx = new DatagramVideoChannel(mtu, (part, _) =>
            {
                if (part.Span.StartsWith("RDX3"u8))
                {
                    parityBytes += part.Length;
                    parityPackets++;
                }
                return ValueTask.CompletedTask;
            }, _ => throw new InvalidOperationException(), videoGeneration: true)
            { KeyFrameRepair = true, PredictionRepair = true, StripedRepair = true, PredictionBudgetPercent = budget };
            for (int i = 1; i <= 100; i++)
            {
                int number = i % 22 + 1;
                int size = number * (mtu - 20) - 150;
                payload += size;
                int before = parityPackets;
                await tx.Write(frame with { Sequence = i, KeyFrame = false, Data = new byte[size] }, default);
                Check(parityPackets == before || number is >= 4 and <= 16 && parityPackets == before + 2);
                Check(tx.PredictionParityBytes == parityBytes && parityBytes == parityPackets * mtu &&
                    parityBytes * (100 - budget) <= payload * budget);
            }
            Check(parityPackets > 0);
        }
        // A successor can be complete before its own parity arrives. While it
        // waits for the missing predecessor, late parity must not publish it.
        foreach (bool stripe in new[] { false, true })
        foreach (bool repairSuccessor in new[] { false, true })
        {
            var link = new Queue<ReadOnlyMemory<byte>>();
            var tx = new DatagramVideoChannel(1200, (part, _) =>
            {
                link.Enqueue(part.ToArray());
                return ValueTask.CompletedTask;
            }, _ => throw new InvalidOperationException(), videoGeneration: true)
            { KeyFrameRepair = true, PredictionRepair = true, StripedRepair = stripe };
            var rx = new DatagramVideoChannel(1200, (_, _) => throw new InvalidOperationException(),
                _ => ValueTask.FromResult(link.Dequeue()), videoGeneration: true, clock: new TestClock())
            {
                KeyFrameRepair = true, PredictionRepair = true, StripedRepair = stripe,
                ReorderBudget = _ => 10, AdaptiveReorder = true
            };
            var continuity = new VideoContinuity();
            await tx.Write(frame with { Data = new byte[60000] }, default);
            Check(continuity.Accept(await rx.Read(default)));
            link.Clear();
            var predecessor = new List<byte[]>();
            var plain = new DatagramVideoChannel(1200, (part, _) =>
            {
                predecessor.Add(part.ToArray());
                return ValueTask.CompletedTask;
            }, _ => throw new InvalidOperationException(), videoGeneration: true);
            await plain.Write(frame with { Sequence = 2, KeyFrame = false, Timestamp100Ns = 330000 }, default);
            foreach (var packet in predecessor.SkipLast(1)) link.Enqueue(packet);
            await tx.Write(frame with { Sequence = 3, KeyFrame = false, Timestamp100Ns = 660000 }, default);
            var arriving = link.ToArray();
            link.Clear();
            foreach (var (pos, packet) in arriving.Index())
                if (!repairSuccessor || pos != predecessor.Count + 1) link.Enqueue(packet);
            link.Enqueue(arriving[^1]);
            link.Enqueue(predecessor[^1]);
            await tx.Write(frame with { Sequence = 4, Timestamp100Ns = 990000 }, default);
            for (int expected = 2; expected <= 4; expected++)
            {
                var output = await rx.Read(default);
                Check(continuity.Accept(output) && output.Sequence == expected && output.Data.SequenceEqual(frame.Data));
            }
            Check(rx.Holds == 1 && rx.Salvaged == 1 && rx.ReadStatistics().ReassemblyDepth == 0);
        }
        int retries = 0, index = 0;
        var forced = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
            _ => retries == 0 ? throw new DatagramSilenceException() : ValueTask.FromResult<ReadOnlyMemory<byte>>(packets[index++]),
            videoGeneration: true, detectSilence: true, missingTailDetected: () => retries++, udpOnly: true);
        Check((await forced.Read(CancellationToken.None)).Sequence == 1 && retries == 1);
        foreach (bool only in new[] { false, true })
        {
            int attempts = 0;
            var silent = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                _ => { attempts++; throw new DatagramSilenceException(); }, detectSilence: true, udpOnly: only);
            try { await silent.Read(CancellationToken.None); Check(false); }
            catch (DatagramSilenceException) { Check(attempts == (only ? 2 : 1)); }
            try { await silent.Read(new CancellationToken(true)); Check(false); }
            catch (OperationCanceledException) { Check(attempts == (only ? 2 : 1)); }
        }
        var malformed = packets[0].ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(12), int.MaxValue);
        incoming.Enqueue(malformed);
        incoming.Enqueue(packets[^1]);
        foreach (var packet in packets.AsEnumerable().Reverse()) incoming.Enqueue(packet);
        var decoded = await channel.Read(CancellationToken.None);
        Check(decoded.Sequence == 1 && decoded.VideoGeneration == 2 && decoded.Data.SequenceEqual(frame.Data));
        Check(decoded.Metadata.SequenceEqual(frame.Metadata) && incoming.Count == 0);
        Check(channel.ReadStatistics().FrameArrivalJitterMs is null);
        packets.Clear();
        await channel.Write(frame with { Sequence = 2, Timestamp100Ns = frame.Timestamp100Ns + 400_000 }, CancellationToken.None);
        foreach (var packet in packets) incoming.Enqueue(packet);
        clock.Now += 50;
        _ = await channel.Read(CancellationToken.None);
        Check(channel.ReadStatistics().FrameArrivalJitterMs == 10);

        var singlePackets = new Queue<byte[]>();
        var reused = new byte[1200];
        var single = new DatagramVideoChannel(1200,
            (packet, _) => { singlePackets.Enqueue(packet.ToArray()); return ValueTask.CompletedTask; },
            _ =>
            {
                var packet = singlePackets.Dequeue();
                packet.CopyTo(reused, 0);
                return ValueTask.FromResult<ReadOnlyMemory<byte>>(reused.AsMemory(0, packet.Length));
            }, videoGeneration: true);
        await single.Write(frame with { Data = [3, 4] }, CancellationToken.None);
        await single.Write(frame with { Sequence = 2, Metadata = [5], Data = [6, 7] }, CancellationToken.None);
        var firstSmall = await single.Read(CancellationToken.None);
        var secondSmall = await single.Read(CancellationToken.None);
        Check(firstSmall.Sequence == 1 && firstSmall.Metadata.SequenceEqual(frame.Metadata) && firstSmall.Data.AsSpan().SequenceEqual(new byte[] { 3, 4 }));
        Check(secondSmall.Sequence == 2 && secondSmall.Metadata.Length == 1 && secondSmall.Metadata[0] == 5 && singlePackets.Count == 0);

        // The first receive supplies a partial frame. A fake-clock jump
        // between receives expires it before the remaining fragments arrive.
        packets.Clear();
        await channel.Write(frame with { Sequence = 2 }, CancellationToken.None);
        var expired = packets.ToArray();
        packets.Clear();
        await channel.Write(frame with { Sequence = 3 }, CancellationToken.None);
        foreach (var packet in expired.Concat(packets)) incoming.Enqueue(packet);
        int reads = 0;
        var retirement = new List<string>();
        var expiring = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask, _ =>
        {
            if (++reads == 2) clock.Now += 151;
            return ValueTask.FromResult(incoming.Dequeue());
        }, videoGeneration: true, clock: clock, recoveryDiagnostic: retirement.Add);
        var recovered = await expiring.Read(CancellationToken.None);
        Check(recovered.Sequence == 3 && recovered.Data.SequenceEqual(frame.Data));
        Check(expiring.ReadStatistics() == new DatagramVideoStatistics(1, 0, 0, DiscardedAssemblies: 1));
        Check(retirement.Any(line => line.Contains("reason=Expired age_ms=151 retired_through=2", StringComparison.Ordinal)));
        {
            // After observing a slow large frame (< 2.5 Mbit/s), a subsequent large frame
            // making steady progress past 1500 ms completes instead of expiring early.
            var slowClock = new TestClock();
            var slowWire = new Queue<ReadOnlyMemory<byte>>();
            int slowReads = 0, slowStepMs = 15;
            var slowChannel = new DatagramVideoChannel(1200,
                (bytes, _) => { slowWire.Enqueue(bytes.ToArray()); return ValueTask.CompletedTask; },
                _ =>
                {
                    if (++slowReads > 1) slowClock.Now += slowStepMs;
                    return ValueTask.FromResult(slowWire.Dequeue());
                }, videoGeneration: true, clock: slowClock);
            var largeFrame = frame with { Sequence = 1, KeyFrame = true, Data = new byte[96 * 1024] };
            await slowChannel.Write(largeFrame, CancellationToken.None);
            Check((await slowChannel.Read(CancellationToken.None)).Sequence == 1);
            // ~85 fragments * 15 ms ≈ 1.26 s -> observed ~610 kbit/s. Now pace frame 2 at 25 ms/fragment (~2.1 s total).
            slowReads = 0;
            slowStepMs = 25;
            await slowChannel.Write(largeFrame with { Sequence = 2 }, CancellationToken.None);
            Check((await slowChannel.Read(CancellationToken.None)).Sequence == 2 &&
                slowChannel.ReadStatistics().DiscardedAssemblies == 0);
        }
        packets.Clear();
        await channel.Write(frame with { Sequence = 5 }, CancellationToken.None);
        foreach (var packet in packets) incoming.Enqueue(packet);
        Check((await expiring.Read(CancellationToken.None)).Sequence == 5);
        Check(expiring.ReadStatistics() == new DatagramVideoStatistics(2, 1, 0, DiscardedAssemblies: 1));
        packets.Clear();
        await channel.SendHeartbeat(CancellationToken.None);
        var heartbeat = packets.Single();
        incoming.Enqueue(expired[0]);
        incoming.Enqueue(heartbeat);
        using (var stop = new CancellationTokenSource())
        {
            int readsDuringIdle = 0;
            var idle = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask, _ =>
            {
                if (++readsDuringIdle == 2) clock.Now += 151;
                if (incoming.TryDequeue(out var message)) return ValueTask.FromResult<ReadOnlyMemory<byte>>(message);
                stop.Cancel();
                return ValueTask.FromCanceled<ReadOnlyMemory<byte>>(stop.Token);
            }, videoGeneration: true, clock: clock);
            try { await idle.Read(stop.Token); throw new IOException("Idle heartbeat returned a video frame"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(idle.ReadStatistics() == new DatagramVideoStatistics(0, 0, 0, DiscardedAssemblies: 1));
        }
        packets.Clear();
        await channel.Write(frame with { Sequence = 9 }, CancellationToken.None);
        packets.Clear();
        await channel.SendHeartbeat(CancellationToken.None);
        var tailHeartbeat = packets.Single();
        Check(tailHeartbeat.Length == 12 && BinaryPrimitives.ReadInt64LittleEndian(tailHeartbeat.AsSpan(4)) == 9);
        int missingTailNotifications = 0;
        incoming.Enqueue(tailHeartbeat);
        incoming.Enqueue(tailHeartbeat);
        await channel.Write(frame with { Sequence = 9 }, CancellationToken.None);
        foreach (var packet in packets.Skip(1)) incoming.Enqueue(packet);
        using (var stop = new CancellationTokenSource())
        {
            var tailReader = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask, _ =>
            {
                if (incoming.TryDequeue(out var message)) return ValueTask.FromResult<ReadOnlyMemory<byte>>(message);
                stop.Cancel();
                return ValueTask.FromCanceled<ReadOnlyMemory<byte>>(stop.Token);
            }, videoGeneration: true, clock: clock, missingTailDetected: () => missingTailNotifications++);
            var recoveredTail = await tailReader.Read(stop.Token);
            Check(recoveredTail.Sequence == 9 && missingTailNotifications == 1);
        }
        packets.Clear();
        await channel.Write(frame with { Sequence = 3 }, CancellationToken.None);
        Check(incoming.Count == 0);

        // Partial last frame expires on the first idle heartbeat. The first refresh
        // may itself be lost. A duplicate heartbeat must not cause a request storm.
        var progress = tailHeartbeat.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(progress.AsSpan(4), 2);
        incoming.Enqueue(expired[0]);
        incoming.Enqueue(progress);
        incoming.Enqueue(progress);
        incoming.Enqueue(progress);
        foreach (var packet in packets) incoming.Enqueue(packet);
        int refreshes = 0, tailReads = 0;
        var partialTail = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask, _ =>
        {
            clock.Now += ++tailReads switch { 2 => 151, 4 => 750, _ => 0 };
            return ValueTask.FromResult(incoming.Dequeue());
        }, videoGeneration: true, clock: clock, missingTailDetected: () => refreshes++);
        Check((await partialTail.Read(CancellationToken.None)).Sequence == 3 && refreshes == 2);
        Check(partialTail.ReadStatistics().DiscardedAssemblies == 1);

        // A large keyframe can take several hundred ms over Wi-Fi. Receiving
        // duplicate fragments must not reset idle time, nor can progress run forever.
        foreach (string mode in new[] { "progress", "wifi", "duplicates", "deadline" })
        {
            var timer = new TestClock();
            var fragments = new Queue<ReadOnlyMemory<byte>>();
            var large = new DatagramVideoChannel(1200, (data, _) =>
            {
                fragments.Enqueue(data.ToArray());
                return ValueTask.CompletedTask;
            }, _ =>
            {
                timer.Now += mode == "duplicates" ? 100 : mode == "progress" ? 1 : 2;
                return ValueTask.FromResult(fragments.Dequeue());
            }, videoGeneration: true, clock: timer);
            byte[] payload = new byte[mode == "wifi" ? 122 * 1024 : 1024 * 1024];
            await large.Write(frame with { Data = payload }, CancellationToken.None);
            if (mode == "duplicates")
            {
                var first = fragments.Peek();
                fragments.Clear();
                for (int i = 0; i < 5; i++) fragments.Enqueue(first);
            }
            await large.Write(frame with { Sequence = 2, Data = new byte[32] }, CancellationToken.None);
            var result = await large.Read(CancellationToken.None);
            bool complete = mode is "progress" or "wifi";
            Check(result.Sequence == (complete ? 1 : 2));
            Check(large.ReadStatistics().DiscardedAssemblies == (complete ? 0 : 1));
        }

        // An incomplete old frame may not delay the completion of a newer one.
        incoming.Enqueue(expired[0]);
        foreach (var packet in packets) incoming.Enqueue(packet);
        retirement.Clear();
        var lossy = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
            _ => ValueTask.FromResult(incoming.Dequeue()), videoGeneration: true, clock: clock, recoveryDiagnostic: retirement.Add);
        Check((await lossy.Read(CancellationToken.None)).Sequence == 3 && incoming.Count == 0);
        Check(retirement.Any(line => line.Contains("reason=NewerFrameCompleted age_ms=0 retired_through=3", StringComparison.Ordinal)));

        // A newer assembly can expire first when the first fragments arrive out of order.
        var newer = packets.ToArray();
        incoming.Enqueue(newer[0]);
        incoming.Enqueue(expired[0]);
        incoming.Enqueue(newer[1]);
        foreach (var packet in expired.Skip(1)) incoming.Enqueue(packet);
        reads = 0;
        var reordered = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask, _ =>
        {
            clock.Now += ++reads switch { 2 => 100, 3 => 51, _ => 0 };
            return ValueTask.FromResult(incoming.Dequeue());
        }, videoGeneration: true, clock: clock);
        Check((await reordered.Read(CancellationToken.None)).Sequence == 2 && incoming.Count == 0);
        packets.Clear();
        var splitMetadata = frame with { Sequence = 6, Metadata = new byte[2307] };
        new Random(6).NextBytes(splitMetadata.Metadata);
        await channel.Write(splitMetadata, CancellationToken.None);
        using (var contiguous = new MemoryStream())
        {
            await MediaProtocol.Write(contiguous, splitMetadata);
            byte[] fragments = packets.SelectMany(packet => packet.Skip(20)).ToArray();
            Check(fragments.SequenceEqual(contiguous.ToArray()));
        }
        foreach (var packet in packets) incoming.Enqueue(packet);
        var splitReceived = await channel.Read(CancellationToken.None);
        Check(splitReceived.Metadata.SequenceEqual(splitMetadata.Metadata) && splitReceived.Data.SequenceEqual(splitMetadata.Data));

        var discard = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
            _ => throw new InvalidOperationException("Unexpected receive"));
        var keyframe = frame with { Data = new byte[4 * 1024 * 1024] };
        // Warm both paths and measure with a synchronously completed sink to
        // isolate managed serialization allocations from native I/O.
        static void Original(MediaFrame value)
        {
            using var staging = new MemoryStream(MediaProtocol.HeaderSize + value.Metadata.Length + value.Data.Length);
            MediaProtocol.Write(staging, value).GetAwaiter().GetResult();
        }
        Original(keyframe);
        discard.Write(keyframe, CancellationToken.None).GetAwaiter().GetResult();
        long start = GC.GetAllocatedBytesForCurrentThread();
        Original(keyframe);
        long original = GC.GetAllocatedBytesForCurrentThread() - start;
        start = GC.GetAllocatedBytesForCurrentThread();
        discard.Write(keyframe, CancellationToken.None).GetAwaiter().GetResult();
        long reduced = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(original >= keyframe.Data.Length && reduced < 16 * 1024);
        Console.WriteLine($"PASS 4 MiB UDP frame staging allocation: previous serialization {original} bytes, current fragment writer {reduced} bytes (synchronous sink)");

        packets.Clear();
        await channel.Write(keyframe, CancellationToken.None);
        long ReadAllocation(IEnumerable<byte[]> order)
        {
            var fragments = new Queue<byte[]>(order);
            var reader = new DatagramVideoChannel(1200, (_, _) => ValueTask.CompletedTask,
                _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(fragments.Dequeue()), videoGeneration: true, clock: new TestClock());
            long before = GC.GetAllocatedBytesForCurrentThread();
            var read = reader.Read(CancellationToken.None).GetAwaiter().GetResult();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(read.Metadata.SequenceEqual(keyframe.Metadata) && read.Data.SequenceEqual(keyframe.Data));
            return allocated;
        }
        long inOrder = ReadAllocation(packets);
        long lateHeader = ReadAllocation(packets.Skip(1).Take(1).Concat(packets.Take(1)).Concat(packets.Skip(2)));
        long reverseOrder = ReadAllocation(packets.AsEnumerable().Reverse());
        Check(lateHeader - inOrder < 64 * 1024);
        Check(reverseOrder - inOrder < keyframe.Data.Length + 32 * 1024);
        Console.WriteLine($"PASS 4 MiB UDP receive allocation: in order={inOrder} bytes, header second={lateHeader} bytes, reverse order={reverseOrder} bytes");

        packets.Clear();
        try
        {
            await channel.Write(frame with { Data = new byte[8 * 1024 * 1024] }, CancellationToken.None);
            throw new InvalidOperationException("An oversized frame was sent over UDP");
        }
        catch (DatagramFrameSizeException error)
        {
            Check(QuicDatagramAttachment.Recoverable(error) && packets.Count == 0);
        }

        Check(DatagramVideoChannel.StripedBudgetCapability(0) is null);
        Check(DatagramVideoChannel.StripedBudgetCapability(3) == DatagramVideoChannel.StripeBudget3Capability);
        Check(DatagramVideoChannel.StripedBudgetCapability(6) == DatagramVideoChannel.StripeBudget6Capability);
        Check(DatagramVideoChannel.StripedBudgetCapability(5) is null);
        Check(DatagramVideoChannel.ParseStripedBudgetCapability(DatagramVideoChannel.StripeBudget3Capability) == 3);
        Check(DatagramVideoChannel.ParseStripedBudgetCapability(DatagramVideoChannel.StripeBudget6Capability) == 6);
        Check(DatagramVideoChannel.ParseStripedBudgetCapability(DatagramVideoChannel.StripeCapability) == 0);
        Check(DatagramVideoChannel.ParseStripedBudgetCapability(null) == 0);

        static bool RejectsParity(SessionClient viewer, bool keyRepair, params string[] capabilities)
        {
            try { viewer.ValidatePredictionRepair(keyRepair, capabilities); return false; }
            catch (AuthenticationException) { return true; }
        }
        foreach (int percent in new[] { 3, 6 })
        {
            using var viewer = new SessionClient { RequestPredictionParityBudgetPercent = percent };
            string marker = DatagramVideoChannel.StripedBudgetCapability(percent)!;
            Check(viewer.PredictionRepairOffer == marker);
            Check(viewer.ValidatePredictionRepair(true, ["h264", marker]) == (true, true, percent));
            Check(viewer.ValidatePredictionRepair(true, ["h264"]) == (false, false, 0));
            Check(RejectsParity(viewer, false, marker));
            Check(RejectsParity(viewer, true, marker, marker));
            Check(RejectsParity(viewer, true, marker, DatagramVideoChannel.StripeCapability));
            Check(RejectsParity(viewer, true, DatagramVideoChannel.StripedBudgetCapability(9 - percent)!));
            foreach (bool hevc in new[] { false, true })
            {
                using var chroma = new SessionClient { RequestPredictionParityBudgetPercent = percent,
                    OfferH264444 = !hevc, OfferHevc444 = hevc };
                Check(chroma.PredictionRepairOffer is null && RejectsParity(chroma, true, marker));
            }
        }

        if (includeSockets)
        {
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            sender.Connect((IPEndPoint)receiver.Client.LocalEndPoint!);
            receiver.Connect((IPEndPoint)sender.Client.LocalEndPoint!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var loopback = new DatagramVideoChannel(1200,
                async (data, ct) => { await sender.SendAsync(data, ct); },
                async ct => (await receiver.ReceiveAsync(ct)).Buffer, videoGeneration: true);
            var reading = loopback.Read(timeout.Token);
            await loopback.Write(frame, timeout.Token);
            Check((await reading).Data.SequenceEqual(frame.Data));
            Console.WriteLine("PASS video datagram frame over real UDP loopback; socket fixture only, encryption not exercised");
        }
        return count;
    }
}
