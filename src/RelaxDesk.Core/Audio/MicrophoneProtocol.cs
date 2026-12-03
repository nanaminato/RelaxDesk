using System.Buffers.Binary;

namespace RelaxDesk.Core;

public sealed record MicrophoneFrame(long Sequence, long Timestamp100ns, byte[] Opus, bool Discontinuity = false)
{
    public override string ToString() => $"Microphone frame {Sequence}";
}

/// <summary>Media frames for an independently authorized microphone session.</summary>
public static class MicrophoneProtocol
{
    public const string Format = "opus-mono-48000-20ms-v2";

    public static bool AcceptFormat(string? offered, string? selected)
    {
        if (selected is null) return false;
        if (selected != Format || selected != offered)
            throw new InvalidDataException("Host selected an unoffered microphone format");
        return true;
    }

    public const int SampleRate = 48000;
    public const int SamplesPerFrame = 960;
    public const int FrameDurationMs = 20;
    public const int DefaultBitrate = 32000;
    public const int MaximumPacketBytes = 1275;
    public const int HeaderBytes = 24;
    const uint Magic = 0x324D4452; // RDM2
    const uint DiscontinuityFlag = 0x80000000;

    public static async Task Write(Stream stream, MicrophoneFrame frame, CancellationToken cancellation = default)
    {
        Validate(frame);
        var message = new byte[HeaderBytes + frame.Opus.Length];
        await Write(stream, frame, message, cancellation);
    }

    // A single writer can reuse its buffer once the returned write completes.
    public static ValueTask Write(Stream stream, MicrophoneFrame frame, Memory<byte> buffer, CancellationToken cancellation)
    {
        Validate(frame);
        int length = HeaderBytes + frame.Opus.Length;
        if (buffer.Length < length) throw new ArgumentException("Microphone write buffer is too small", nameof(buffer));
        var message = buffer.Span[..length];
        BinaryPrimitives.WriteUInt32LittleEndian(message, Magic);
        BinaryPrimitives.WriteInt64LittleEndian(message[4..], frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(message[12..], frame.Timestamp100ns);
        BinaryPrimitives.WriteUInt32LittleEndian(message[20..],
            (uint)frame.Opus.Length | (frame.Discontinuity ? DiscontinuityFlag : 0));
        frame.Opus.CopyTo(message[HeaderBytes..]);
        return stream.WriteAsync(buffer[..length], cancellation);
    }

    public static Task<MicrophoneFrame> Read(Stream stream, CancellationToken cancellation = default) =>
        Read(stream, new byte[HeaderBytes], cancellation);

    // The returned frame owns its payload. The caller may reuse the header after awaiting this read.
    public static async Task<MicrophoneFrame> Read(Stream stream, Memory<byte> headerBuffer, CancellationToken cancellation)
    {
        if (headerBuffer.Length < HeaderBytes)
            throw new ArgumentException("Microphone read buffer is too small", nameof(headerBuffer));
        var header = headerBuffer[..HeaderBytes];
        int initial = await stream.ReadAsync(header, cancellation);
        if (initial == 0) throw new EndOfStreamException("Microphone attachment closed between frames");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        await ReadRemainder(header[initial..]);
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(header.Span[4..]);
        long timestamp = BinaryPrimitives.ReadInt64LittleEndian(header.Span[12..]);
        uint packedLength = BinaryPrimitives.ReadUInt32LittleEndian(header.Span[20..]);
        uint length = packedLength & ~DiscontinuityFlag;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header.Span) != Magic || sequence <= 0 ||
            timestamp < 0 || length is < 1 or > MaximumPacketBytes)
            throw new InvalidDataException("Invalid microphone frame header");
        var packet = new byte[length];
        await ReadRemainder(packet);
        return new(sequence, timestamp, packet, (packedLength & DiscontinuityFlag) != 0);

        async ValueTask ReadRemainder(Memory<byte> remaining)
        {
            try { await stream.ReadExactlyAsync(remaining, deadline.Token); }
            catch (EndOfStreamException error)
            {
                throw new InvalidDataException("Truncated microphone frame", error);
            }
            catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new IOException("Microphone frame did not complete before the read deadline", error);
            }
        }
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
    long next = 1, newest, newestCaptureTimestamp;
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

    public bool Push(MicrophoneFrame frame) => Push(frame, takeOwnership: false);

    // The caller relinquishes the payload, which will be delivered to the consumer.
    internal bool PushOwned(MicrophoneFrame frame)
    {
        if (Push(frame, takeOwnership: true)) return true;
        Array.Clear(frame.Opus);
        return false;
    }

    bool Push(MicrophoneFrame frame, bool takeOwnership)
    {
        MicrophoneProtocol.Validate(frame);
        lock (sync)
        {
            bool startsCapture = frame.Discontinuity && frame.Sequence > newest;
            if (frame.Sequence > long.MaxValue - 32 || (!startsCapture && frame.Sequence < next) ||
                packets.ContainsKey(frame.Sequence))
                return false;
            if (startsCapture)
            {
                ClearPackets();
                next = frame.Sequence;
                playing = false;
                missing = 0;
                newestCaptureTimestamp = frame.Timestamp100ns;
            }
            else if (frame.Sequence > newest)
                newestCaptureTimestamp = Math.Max(newestCaptureTimestamp, frame.Timestamp100ns);
            newest = Math.Max(newest, frame.Sequence);
            long oldestPlayable = Math.Max(next, newest - capacity + 1);
            while (packets.Count > 0 && packets.First().Key < oldestPlayable)
                DiscardFirst();
            if (frame.Sequence < oldestPlayable) return false;
            var retained = takeOwnership ? frame : frame with { Opus = frame.Opus.ToArray() };
            packets.Add(frame.Sequence, (retained, clock.GetTimestamp()));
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
            {
                var age = clock.GetElapsedTime(packet.Value.ReceivedAt, now);
                // Compare source timestamps only within a capture epoch. A
                // reliable transport can deliver old and fresh frames together.
                long captureLag = newestCaptureTimestamp - packet.Value.Frame.Timestamp100ns;
                if (age < TimeSpan.Zero || age > MaximumAge || captureLag > MaximumAge.Ticks)
                    discardThrough = packet.Key;
            }
            if (discardThrough >= next)
            {
                next = discardThrough + 1;
                while (packets.Count > 0 && packets.First().Key < next)
                    DiscardFirst();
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
            // During a capture pause the sender may not have allocated any of
            // the speculative sequence numbers consumed while concealing.
            if (packets.Count == 0) next = newest + 1;
            return MicrophonePlayout.Silence;
        }
    }

    // Older packets are never made playable again after mute or permission loss.
    public void Flush()
    {
        lock (sync)
        {
            ClearPackets();
            next = Math.Max(next, newest + 1);
            playing = false;
            missing = 0;
        }
    }

    void DiscardFirst()
    {
        var first = packets.First();
        Array.Clear(first.Value.Frame.Opus);
        packets.Remove(first.Key);
    }

    void ClearPackets()
    {
        foreach (var packet in packets.Values) Array.Clear(packet.Frame.Opus);
        packets.Clear();
    }
}
