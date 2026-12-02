using System.Buffers.Binary;
using RelaxDesk.Core;

internal static class MicrophoneChecks
{
    sealed class TestClock : TimeProvider
    {
        public long Timestamp;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Timestamp;
    }

    public static async Task<int> Run()
    {
        int checks = 0;
        void Check(bool matched)
        {
            if (!matched) throw new InvalidOperationException($"Microphone check {checks + 1} failed");
            checks++;
        }
        var first = new MicrophoneFrame(7, 120_000, [1, 2, 3]);
        using var stream = new MemoryStream();
        await MicrophoneProtocol.Write(stream, first);
        stream.Position = 0;
        var parsed = await MicrophoneProtocol.Read(stream);
        Check(parsed.Sequence == first.Sequence && parsed.Timestamp100ns == first.Timestamp100ns &&
            parsed.Opus.SequenceEqual(first.Opus));

        byte[] badHeader = stream.ToArray()[..MicrophoneProtocol.HeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(badHeader.AsSpan(20), int.MaxValue);
        try { await MicrophoneProtocol.Read(new MemoryStream(badHeader)); Check(false); }
        catch (InvalidDataException) { checks++; }

        var buffer = new MicrophoneJitterBuffer();
        Check(buffer.Push(first) && !buffer.Push(first));
        Check(buffer.Take(out _) == MicrophonePlayout.Silence);
        Check(buffer.Push(first with { Sequence = 9 }));
        Check(buffer.Take(out var frame) == MicrophonePlayout.Decode && frame?.Sequence == 7);
        Check(buffer.Take(out _) == MicrophonePlayout.Conceal);
        Check(!buffer.Push(first with { Sequence = 8 }));
        Check(buffer.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 9);
        for (int index = 0; index < 3; index++) Check(buffer.Take(out _) == MicrophonePlayout.Conceal);
        Check(buffer.Take(out _) == MicrophonePlayout.Silence);
        for (int sequence = 10; sequence < 50; sequence++) buffer.Push(first with { Sequence = sequence });
        Check(buffer.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 44);
        buffer.Flush();
        Check(buffer.Take(out _) == MicrophonePlayout.Silence && !buffer.Push(first with { Sequence = 49 }));

        var clock = new TestClock();
        var stalled = new MicrophoneJitterBuffer(clock: clock);
        stalled.Push(first);
        stalled.Push(first with { Sequence = 8 });
        clock.Timestamp += 121;
        Check(stalled.Take(out _) == MicrophonePlayout.Silence && !stalled.Push(first));
        stalled.Push(first with { Sequence = 9 });
        stalled.Push(first with { Sequence = 10 });
        Check(stalled.Take(out frame) == MicrophonePlayout.Decode && frame?.Sequence == 9);

        var framer = new MicrophonePcmFramer();
        var pcm = Enumerable.Repeat((short)16000, 480).ToArray();
        var samples = new List<(short[] Slices, long Timestamp)>();
        void Collect(ReadOnlySpan<short> chunk, long timestamp) => samples.Add((chunk.ToArray(), timestamp));
        double peak = framer.Append(pcm, 1000, false, .5, false, Collect);
        Check(samples.Count == 0 && Math.Abs(peak - 8000 / 32768d) < 1e-8);
        framer.Append(pcm, 101_000, false, .5, false, Collect);
        Check(samples is [{ Timestamp: 1000 }] && samples[0].Slices.All(value => value == 8000));
        framer.Append(pcm, 201_000, false, 1, false, Collect);
        framer.Append(pcm, 301_000, false, 1, true, Collect);
        framer.Append(pcm, 401_000, false, 1, true, Collect);
        Check(samples.Count == 2 && samples[1].Timestamp == 301_000 && samples[1].Slices.All(value => value == 0));
        Console.WriteLine($"PASS {checks} microphone framing, gain, mute, bounded reorder and loss checks");
        return checks;
    }
}
