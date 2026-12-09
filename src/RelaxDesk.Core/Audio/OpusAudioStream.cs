using System.Buffers.Binary;

namespace RelaxDesk.Core.Audio;

// One instance per direction and attachment. The caller owns the codec and the
// attachment lifetime. Reuse the wire buffer across packets.
public sealed class OpusAudioStream
{
    private const uint Magic = 0x314F4452; // RDO1
    private const int HeaderBytes = 24;
    private readonly byte[] _buffer = new byte[HeaderBytes + SystemAudioFormat.MaximumOpusBytes];
    private long _lastSequence, _lastTimestamp;

    public Memory<byte> Payload => _buffer.AsMemory(HeaderBytes);

    public ValueTask Write(Stream stream, int bytes, long sequence, long timestamp, bool discontinuity, CancellationToken ct)
    {
        Validate(bytes, sequence, timestamp, discontinuity);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer, Magic);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(4), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(12), timestamp);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(20), (ushort)bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(22), discontinuity ? (ushort)1 : (ushort)0);
        return stream.WriteAsync(_buffer.AsMemory(0, HeaderBytes + bytes), ct);
    }

    public async ValueTask<(int Bytes, long Sequence, long Timestamp, bool Discontinuity)> Read(Stream stream, CancellationToken ct)
    {
        await stream.ReadExactlyAsync(_buffer.AsMemory(0, HeaderBytes), ct);
        int bytes = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(20));
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(22));
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(_buffer.AsSpan(4));
        long timestamp = BinaryPrimitives.ReadInt64LittleEndian(_buffer.AsSpan(12));
        if (BinaryPrimitives.ReadUInt32LittleEndian(_buffer) != Magic || flags > 1)
            throw new InvalidDataException("Invalid Opus audio header");
        Validate(bytes, sequence, timestamp, flags == 1);
        await stream.ReadExactlyAsync(Payload[..bytes], ct);
        return (bytes, sequence, timestamp, flags == 1);
    }

    private void Validate(int bytes, long sequence, long timestamp, bool discontinuity)
    {
        if (bytes is < 1 or > SystemAudioFormat.MaximumOpusBytes || sequence <= _lastSequence || timestamp < 0 ||
            (!discontinuity && (sequence - _lastSequence != 1 || timestamp < _lastTimestamp)))
            throw new InvalidDataException("Invalid Opus audio packet");
        _lastSequence = sequence;
        _lastTimestamp = timestamp;
    }
}
