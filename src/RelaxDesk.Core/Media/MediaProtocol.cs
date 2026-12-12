using System.Buffers;
using System.Buffers.Binary;
using System.Threading.Channels;

namespace RelaxDesk.Core.Media;

public enum MediaCodec : ushort { DeflateBgra = 1, H264 = 2, H264444 = 3, DeflateBgraTiles = 4, DeflateBgraDelta = 5, Hevc = 6 }
public sealed record MediaFrame(MediaCodec Codec, long Sequence, long Timestamp100Ns, int Width, int Height,
    bool KeyFrame, bool HardwareEncoded, long CaptureMicroseconds, long EncodeMicroseconds, byte[] Metadata, byte[] Data,long DisplayGeneration=0,int VideoGeneration=0);

public static class MediaProtocol
{
    public const int HeaderSize = 72, PayloadLimit = 32 * 1024 * 1024, MetadataLimit = 1024 * 1024;
    public const string Hevc = "hevc";
    public static bool CanStartPath(MediaFrame frame) => frame.Codec switch
    {
        MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles => true,
        MediaCodec.DeflateBgraDelta => false,
        _ => frame.KeyFrame
    };

    public static bool IsStandardVideo(MediaCodec? codec) => codec is MediaCodec.H264 or MediaCodec.Hevc;
    public const string H264444SixThreads = "h264-444-six-threads";
    public const string H264444ShortGop = "h264-444-short-gop-test";
    private const uint Magic = 0x324D4452; // RDM2

    private static void Validate(MediaFrame frame)
    {
        if (frame.Codec is not (MediaCodec.DeflateBgra or MediaCodec.H264 or MediaCodec.H264444 or MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta or MediaCodec.Hevc) ||
            (frame.Codec == MediaCodec.Hevc && (!frame.HardwareEncoded || ((frame.Width | frame.Height) & 1) != 0)) ||
            (frame.Codec == MediaCodec.DeflateBgraDelta && (frame.KeyFrame || frame.HardwareEncoded)) ||
            (frame.Codec == MediaCodec.DeflateBgraTiles && (!frame.KeyFrame || frame.HardwareEncoded)) ||
            frame.Sequence <= 0 || frame.Timestamp100Ns < 0 ||
            frame.Width <= 0 || frame.Height <= 0 || (long)frame.Width * frame.Height > 8_294_400 ||
            frame.Metadata.Length > MetadataLimit || frame.Data.Length is <= 0 or > PayloadLimit ||
            frame.CaptureMicroseconds < 0 || frame.EncodeMicroseconds < 0||frame.DisplayGeneration is <0 or >1_000_000||frame.VideoGeneration is <0 or >1_000_000)
            throw new InvalidDataException("Invalid binary media frame");
    }
    public static async Task Write(Stream stream, MediaFrame frame, CancellationToken ct = default)
    {
        Validate(frame);
        // Bound copying on large frames. Payload ownership stays with the caller.
        int prefix = HeaderSize + frame.Metadata.Length;
        int total = prefix + frame.Data.Length;
        int packed = total <= 4096 ? total : prefix <= 4096 ? prefix : HeaderSize;
        var buffer = ArrayPool<byte>.Shared.Rent(packed);
        try
        {
            WriteValidatedHeader(frame, buffer);
            if (packed >= prefix) frame.Metadata.CopyTo(buffer, HeaderSize);
            if (packed == total) frame.Data.CopyTo(buffer, prefix);
            await stream.WriteAsync(buffer.AsMemory(0, packed), ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        if (packed < prefix) await stream.WriteAsync(frame.Metadata, ct).ConfigureAwait(false);
        if (packed < total) await stream.WriteAsync(frame.Data, ct).ConfigureAwait(false);
    }

    internal static void WriteHeader(MediaFrame frame, Span<byte> header)
    {
        Validate(frame);
        WriteValidatedHeader(frame, header);
    }

    private static void WriteValidatedHeader(MediaFrame frame, Span<byte> header)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6), (ushort)frame.Codec);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8), (frame.KeyFrame ? 1u : 0) | (frame.HardwareEncoded ? 2u : 0));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(12), frame.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16), frame.Height);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(20), frame.Metadata.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24), frame.Data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28),frame.VideoGeneration);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(32), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(40), frame.Timestamp100Ns);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(48), frame.CaptureMicroseconds);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(56), frame.EncodeMicroseconds);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(64), frame.DisplayGeneration);
    }
    public static Task<MediaFrame> Read(Stream stream, CancellationToken ct = default,bool displayGeneration=false,bool videoGeneration=false)
        => Read(stream, ct, displayGeneration, videoGeneration, null);

    internal static async Task<MediaFrame> Read(Stream stream, CancellationToken ct, bool displayGeneration, bool videoGeneration,
        Func<MediaFrame, CancellationToken, Task>? readLosslessBody)
    {
        var header = ArrayPool<byte>.Shared.Rent(HeaderSize);
        MediaFrame frame;
        int metadata, payload;
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, HeaderSize), ct).ConfigureAwait(false);
            frame = ReadHeader(header, displayGeneration, videoGeneration, out metadata, out payload);
        }
        finally { ArrayPool<byte>.Shared.Return(header); }
        frame = frame with { Metadata = new byte[metadata], Data = new byte[payload] };
        if (readLosslessBody is not null && frame.Codec is (MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta))
        {
            await readLosslessBody(frame, ct).ConfigureAwait(false);
            return frame;
        }
        await stream.ReadExactlyAsync(frame.Metadata, ct); await stream.ReadExactlyAsync(frame.Data, ct); return frame;
    }

    internal static MediaFrame ReadDatagramFrame(ReadOnlySpan<byte> bytes, long sequence, bool displayGeneration, bool videoGeneration)
    {
        var frame = ReadDatagramHeader(bytes, sequence, bytes.Length, displayGeneration, videoGeneration, out int metadata, out int payload);
        return frame with { Metadata = bytes.Slice(HeaderSize, metadata).ToArray(), Data = bytes.Slice(HeaderSize + metadata, payload).ToArray() };
    }

    internal static MediaFrame ReadDatagramHeader(ReadOnlySpan<byte> header, long sequence, int length,
        bool displayGeneration, bool videoGeneration, out int metadata, out int payload)
    {
        var frame = ReadHeader(header, displayGeneration, videoGeneration, out metadata, out payload);
        if (frame.Sequence != sequence || HeaderSize + (long)metadata + payload != length)
            throw new InvalidDataException("Datagram frame binding mismatch");
        return frame;
    }

    private static MediaFrame ReadHeader(ReadOnlySpan<byte> header, bool displayGeneration, bool videoGeneration, out int metadata, out int payload)
    {
        int video = BinaryPrimitives.ReadInt32LittleEndian(header[28..]);
        long display = BinaryPrimitives.ReadInt64LittleEndian(header[64..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) != 2 ||
            (videoGeneration ? video is < 1 or > 1_000_000 : video != 0) ||
            (displayGeneration ? display is < 1 or > 1_000_000 : display != 0))
            throw new InvalidDataException("Unknown binary media version/header");
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        metadata = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        payload = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        if ((flags & ~3u) != 0 || metadata < 0 || metadata > MetadataLimit || payload <= 0 || payload > PayloadLimit)
            throw new InvalidDataException("Binary media size/flags rejected");
        var frame = new MediaFrame((MediaCodec)BinaryPrimitives.ReadUInt16LittleEndian(header[6..]),
            BinaryPrimitives.ReadInt64LittleEndian(header[32..]), BinaryPrimitives.ReadInt64LittleEndian(header[40..]),
            BinaryPrimitives.ReadInt32LittleEndian(header[12..]), BinaryPrimitives.ReadInt32LittleEndian(header[16..]),
            (flags & 1) != 0, (flags & 2) != 0, BinaryPrimitives.ReadInt64LittleEndian(header[48..]), BinaryPrimitives.ReadInt64LittleEndian(header[56..]), [], [1], display, video);
        Validate(frame); // Reject invalid dimensions/codec before allocating payload.
        return frame;
    }
}

public sealed class LatestQueue<T>
{
    private readonly Channel<T> _channel;
    private long _dropped;
    public LatestQueue(int capacity = 2, Action<T>? onDrop = null) => _channel = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
    { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true }, item =>
    {
        Interlocked.Increment(ref _dropped);
        onDrop?.Invoke(item);
    });
    public long Dropped => Interlocked.Read(ref _dropped);
    public int Depth => _channel.Reader.Count;
    public bool Write(T value) => _channel.Writer.TryWrite(value);
    private readonly object _space = new();
    private int _waiting;

    // Single producer. Recheck periodically for control changes even when the sender stalls.
    public void WaitForSpace(int limit, int milliseconds)
    {
        lock (_space)
        {
            Interlocked.Exchange(ref _waiting, 1);
            try { if (Depth >= limit) Monitor.Wait(_space, milliseconds); }
            finally { Volatile.Write(ref _waiting, 0); }
        }
    }

    private void SignalSpace()
    {
        if (Volatile.Read(ref _waiting) != 0)
            lock (_space) Monitor.Pulse(_space);
    }

    public ValueTask<T> Read(CancellationToken token)
    {
        var read = _channel.Reader.ReadAsync(token);
        // A pending read consumes the next write directly, without occupying a queue slot.
        if (read.IsCompletedSuccessfully) SignalSpace();
        return read;
    }

    public bool TryRead(out T? value)
    {
        if (!_channel.Reader.TryRead(out value)) return false;
        SignalSpace();
        return true;
    }
    public void Complete(Exception? error = null) => _channel.Writer.TryComplete(error);
}

// A caller allowing sequence gaps must validate the exact reference used by the frame.
public sealed class VideoContinuity
{
    private long _sequence;
    public bool NeedsKeyFrame { get; private set; } = true;
    public void RequireKeyFrame() => NeedsKeyFrame = true;
    public bool Accept(MediaFrame frame, bool allowSequenceGap = false)
    {
        if (frame.Sequence <= _sequence) throw new InvalidDataException("Replayed/out-of-order media frame");
        if (!allowSequenceGap && _sequence != 0 && frame.Sequence != _sequence + 1) NeedsKeyFrame = true;
        _sequence = frame.Sequence;
        if (frame.KeyFrame) NeedsKeyFrame = false;
        return !NeedsKeyFrame;
    }
}
