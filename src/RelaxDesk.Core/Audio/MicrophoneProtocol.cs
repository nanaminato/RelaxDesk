using System.Buffers.Binary;

namespace RelaxDesk.Core;

public sealed record MicrophoneFrame(long Sequence, long Timestamp100ns, byte[] Opus)
{
    public override string ToString() => $"Microphone frame {Sequence}";
}

/// <summary>Version 1 media frames. The caller must bind the stream to an independently authorized microphone session.</summary>
public static class MicrophoneProtocol
{
    public const int SampleRate = 48000;
    public const int SamplesPerFrame = 960;
    public const int FrameDurationMs = 20;
    public const int DefaultBitrate = 32000;
    public const int MaximumPacketBytes = 1275;
    public const int HeaderBytes = 24;
    const uint Magic = 0x314D4452; // RDM1

    public static async Task Write(Stream stream, MicrophoneFrame frame, CancellationToken cancellation = default)
    {
        Validate(frame);
        var message = new byte[HeaderBytes + frame.Opus.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(message, Magic);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(4), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(12), frame.Timestamp100ns);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(20), frame.Opus.Length);
        frame.Opus.CopyTo(message.AsSpan(HeaderBytes));
        await stream.WriteAsync(message, cancellation);
    }

    public static async Task<MicrophoneFrame> Read(Stream stream, CancellationToken cancellation = default)
    {
        var header = new byte[HeaderBytes];
        await stream.ReadExactlyAsync(header, cancellation);
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(4));
        long timestamp = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(12));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || sequence <= 0 ||
            timestamp < 0 || length is < 1 or > MaximumPacketBytes)
            throw new InvalidDataException("Invalid microphone frame header");
        var packet = new byte[length];
        await stream.ReadExactlyAsync(packet, cancellation);
        return new(sequence, timestamp, packet);
    }

    internal static void Validate(MicrophoneFrame frame)
    {
        if (frame.Sequence <= 0 || frame.Timestamp100ns < 0 ||
            frame.Opus is not { Length: >= 1 and <= MaximumPacketBytes })
            throw new InvalidDataException("Invalid microphone frame");
    }
}

public enum MicrophonePlayout { Silence, Decode, Conceal }

/// <summary>Bounded reorder buffer for one authorized capture epoch. Take is called every 20 ms.</summary>
public sealed class MicrophoneJitterBuffer
{
    readonly object sync = new();
    readonly SortedDictionary<long, (MicrophoneFrame Frame, long ReceivedAt)> packets = new();
    readonly TimeProvider clock;
    static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(120);
    readonly int capacity, prefill;
    const int MaximumConsecutiveConcealment = 3;
    long next = 1, newest;
    bool playing;
    int missing;

    public MicrophoneJitterBuffer(int capacity = 6, int prefill = 2, TimeProvider? clock = null)
    {
        if (capacity is < 2 or > 16 || prefill < 1 || prefill > capacity)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
        this.prefill = prefill;
        this.clock = clock ?? TimeProvider.System;
    }

    public bool Push(MicrophoneFrame frame)
    {
        MicrophoneProtocol.Validate(frame);
        lock (sync)
        {
            if (frame.Sequence > long.MaxValue - 32 || frame.Sequence < next || packets.ContainsKey(frame.Sequence))
                return false;
            newest = Math.Max(newest, frame.Sequence);
            long oldestPlayable = Math.Max(next, newest - capacity + 1);
            while (packets.Count > 0 && packets.First().Key < oldestPlayable)
                packets.Remove(packets.First().Key);
            if (frame.Sequence < oldestPlayable) return false;
            packets.Add(frame.Sequence, (frame with { Opus = frame.Opus.ToArray() }, clock.GetTimestamp()));
            if (next < oldestPlayable)
            {
                next = oldestPlayable;
                playing = false;
                missing = 0;
            }
            return true;
        }
    }

    public MicrophonePlayout Take(out MicrophoneFrame? frame)
    {
        lock (sync)
        {
            frame = null;
            long now = clock.GetTimestamp();
            long discardThrough = next - 1;
            foreach (var packet in packets)
                if (clock.GetElapsedTime(packet.Value.ReceivedAt, now) > MaximumAge)
                    discardThrough = packet.Key;
            if (discardThrough >= next)
            {
                next = discardThrough + 1;
                while (packets.Count > 0 && packets.First().Key < next)
                    packets.Remove(packets.First().Key);
                playing = false;
                missing = 0;
            }
            if (!playing)
            {
                if (packets.Count < prefill) return MicrophonePlayout.Silence;
                next = packets.First().Key;
                playing = true;
            }
            if (packets.Remove(next++, out var found))
            {
                frame = found.Frame;
                missing = 0;
                return MicrophonePlayout.Decode;
            }
            if (++missing <= MaximumConsecutiveConcealment) return MicrophonePlayout.Conceal;
            playing = false;
            return MicrophonePlayout.Silence;
        }
    }

    // Older packets are never made playable again after mute or permission loss.
    public void Flush()
    {
        lock (sync)
        {
            packets.Clear();
            next = Math.Max(next, newest + 1);
            playing = false;
            missing = 0;
        }
    }
}
