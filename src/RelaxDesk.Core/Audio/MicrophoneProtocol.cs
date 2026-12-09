using System.Buffers.Binary;

namespace RelaxDesk.Core.Audio;

public sealed record MicrophoneFrame(long Sequence, long Timestamp100Ns, byte[] Opus, bool Discontinuity = false)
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
    private const uint Magic = 0x324D4452; // RDM2
    private const uint DiscontinuityFlag = 0x80000000;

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
        BinaryPrimitives.WriteInt64LittleEndian(message[12..], frame.Timestamp100Ns);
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
        if (frame.Sequence <= 0 || frame.Timestamp100Ns < 0 ||
            frame.Opus is not { Length: >= 1 and <= MaximumPacketBytes })
            throw new InvalidDataException("Invalid microphone frame");
    }
}

public enum MicrophonePlayout { Silence, Decode, Conceal }

/// <summary>Bounded reorder buffer for one authorized capture epoch. Take is called every 20 ms.</summary>
public sealed class MicrophoneJitterBuffer
{
    private readonly object _sync = new();
    private readonly SortedDictionary<long, (MicrophoneFrame Frame, long ReceivedAt)> _packets = new();
    private readonly TimeProvider _clock;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(120);
    private readonly int _capacity, _prefill;
    private const int MaximumConsecutiveConcealment = 3;
    private long _next = 1, _newest, _newestCaptureTimestamp;
    private bool _playing;
    private int _missing;

    public MicrophoneJitterBuffer(int capacity = 6, int prefill = 2, TimeProvider? clock = null)
    {
        if (capacity is < 2 or > 16 || prefill < 1 || prefill > capacity)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this._capacity = capacity;
        this._prefill = prefill;
        this._clock = clock ?? TimeProvider.System;
    }

    public bool Push(MicrophoneFrame frame) => Push(frame, takeOwnership: false);

    // The caller relinquishes the payload, which will be delivered to the consumer.
    internal bool PushOwned(MicrophoneFrame frame)
    {
        if (Push(frame, takeOwnership: true)) return true;
        Array.Clear(frame.Opus);
        return false;
    }

    private bool Push(MicrophoneFrame frame, bool takeOwnership)
    {
        MicrophoneProtocol.Validate(frame);
        lock (_sync)
        {
            bool startsCapture = frame.Discontinuity && frame.Sequence > _newest;
            if (frame.Sequence > long.MaxValue - 32 || (!startsCapture && frame.Sequence < _next) ||
                _packets.ContainsKey(frame.Sequence))
                return false;
            if (startsCapture)
            {
                ClearPackets();
                _next = frame.Sequence;
                _playing = false;
                _missing = 0;
                _newestCaptureTimestamp = frame.Timestamp100Ns;
            }
            else if (frame.Sequence > _newest)
                _newestCaptureTimestamp = Math.Max(_newestCaptureTimestamp, frame.Timestamp100Ns);
            _newest = Math.Max(_newest, frame.Sequence);
            long oldestPlayable = Math.Max(_next, _newest - _capacity + 1);
            while (_packets.Count > 0 && _packets.First().Key < oldestPlayable)
                DiscardFirst();
            if (frame.Sequence < oldestPlayable) return false;
            var retained = takeOwnership ? frame : frame with { Opus = frame.Opus.ToArray() };
            _packets.Add(frame.Sequence, (retained, _clock.GetTimestamp()));
            if (_next < oldestPlayable)
            {
                _next = oldestPlayable;
                _playing = false;
                _missing = 0;
            }
            return true;
        }
    }

    public MicrophonePlayout Take(out MicrophoneFrame? frame)
    {
        lock (_sync)
        {
            frame = null;
            long now = _clock.GetTimestamp();
            long discardThrough = _next - 1;
            foreach (var packet in _packets)
            {
                var age = _clock.GetElapsedTime(packet.Value.ReceivedAt, now);
                // Compare source timestamps only within a capture epoch. A
                // reliable transport can deliver old and fresh frames together.
                long captureLag = _newestCaptureTimestamp - packet.Value.Frame.Timestamp100Ns;
                if (age < TimeSpan.Zero || age > MaximumAge || captureLag > MaximumAge.Ticks)
                    discardThrough = packet.Key;
            }
            if (discardThrough >= _next)
            {
                _next = discardThrough + 1;
                while (_packets.Count > 0 && _packets.First().Key < _next)
                    DiscardFirst();
                _playing = false;
                _missing = 0;
            }
            if (!_playing)
            {
                if (_packets.Count < _prefill) return MicrophonePlayout.Silence;
                _next = _packets.First().Key;
                _playing = true;
            }
            if (_packets.Remove(_next++, out var found))
            {
                frame = found.Frame;
                _missing = 0;
                return MicrophonePlayout.Decode;
            }
            if (++_missing <= MaximumConsecutiveConcealment) return MicrophonePlayout.Conceal;
            _playing = false;
            // During a capture pause the sender may not have allocated any of
            // the speculative sequence numbers consumed while concealing.
            if (_packets.Count == 0) _next = _newest + 1;
            return MicrophonePlayout.Silence;
        }
    }

    // Older packets are never made playable again after mute or permission loss.
    public void Flush()
    {
        lock (_sync)
        {
            ClearPackets();
            _next = Math.Max(_next, _newest + 1);
            _playing = false;
            _missing = 0;
        }
    }

    private void DiscardFirst()
    {
        var first = _packets.First();
        Array.Clear(first.Value.Frame.Opus);
        _packets.Remove(first.Key);
    }

    private void ClearPackets()
    {
        foreach (var packet in _packets.Values) Array.Clear(packet.Frame.Opus);
        _packets.Clear();
    }
}
