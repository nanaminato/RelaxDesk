using System.Buffers;
using System.Buffers.Binary;
using System.Threading.Channels;

namespace RelaxDesk.Core.Media;

public enum MediaCodec : ushort { DeflateBgra = 1, H264 = 2, H264444 = 3, DeflateBgraTiles = 4, DeflateBgraDelta = 5, Hevc = 6, Av1 = 7, Hevc444 = 8 }

public sealed record MediaFrame(MediaCodec Codec, long Sequence, long Timestamp100Ns, int Width, int Height,
    bool KeyFrame, bool HardwareEncoded, long CaptureMicroseconds, long EncodeMicroseconds, byte[] Metadata, byte[] Data, long DisplayGeneration = 0, int VideoGeneration = 0,
    bool HevcHdr = false);

public static class MediaProtocol
{
    // Capture metadata v1 without dirty rectangles, moves or pointer shape.
    public static byte[] EmptyCaptureMetadata()
    {
        var header = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(header, 1);
        return header;
    }

    public const int HeaderSize = 72, PayloadLimit = 32 * 1024 * 1024, MetadataLimit = 1024 * 1024;
    public const string Hevc = "hevc";
    public const string Av1 = "av1";
    public const string Hevc444 = "hevc-444";
    public const string ChromaFfmpegBackend = "chroma-ffmpeg-backend";
    public const string HybridTextRefinement = "hybrid-text-refine";
    public const string H264444SixThreads = "h264-444-six-threads";
    public const string H264444ShortGop = "h264-444-short-gop-test";
    private const uint Magic = 0x324D4452; // RDM2

    internal readonly record struct ParsedHeader(
        MediaCodec Codec,
        long Sequence,
        long Timestamp100Ns,
        int Width,
        int Height,
        bool KeyFrame,
        bool HardwareEncoded,
        long CaptureMicroseconds,
        long EncodeMicroseconds,
        long DisplayGeneration,
        int VideoGeneration,
        int MetadataLength,
        int PayloadLength,
        bool HevcHdr)
    {
        public MediaFrame CreateFrame(byte[] metadata, byte[] data) =>
            new(Codec, Sequence, Timestamp100Ns, Width, Height, KeyFrame, HardwareEncoded,
                CaptureMicroseconds, EncodeMicroseconds, metadata, data, DisplayGeneration, VideoGeneration, HevcHdr);
    }

    public static bool CanStartPath(MediaFrame frame) => frame.Codec switch
    {
        MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles => true,
        MediaCodec.DeflateBgraDelta => false,
        _ => frame.KeyFrame
    };

    public static bool IsStandardVideo(MediaCodec? codec) => codec is MediaCodec.H264 or MediaCodec.Hevc or MediaCodec.Av1;

    public static bool IsHighChromaVideo(MediaCodec? codec) => codec is MediaCodec.H264444 or MediaCodec.Hevc444;

    private static void ValidateFields(MediaCodec codec, long sequence, long timestamp100Ns, int width, int height,
        bool keyFrame, bool hardwareEncoded, long captureMicroseconds, long encodeMicroseconds,
        int metadataLength, int payloadLength, long displayGeneration, int videoGeneration, bool hevcHdr)
    {
        if (hevcHdr && codec != MediaCodec.Hevc || codec is not (MediaCodec.DeflateBgra or MediaCodec.H264 or MediaCodec.H264444 or MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta or MediaCodec.Hevc or MediaCodec.Av1 or MediaCodec.Hevc444) ||
            (codec is MediaCodec.Hevc or MediaCodec.Av1 && (!hardwareEncoded || ((width | height) & 1) != 0)) ||
            (codec == MediaCodec.Hevc444 && ((width | height) & 1) != 0) ||
            (codec == MediaCodec.DeflateBgraDelta && (keyFrame || hardwareEncoded)) ||
            (codec == MediaCodec.DeflateBgraTiles && (!keyFrame || hardwareEncoded)) ||
            sequence <= 0 || timestamp100Ns < 0 ||
            width <= 0 || height <= 0 || (long)width * height > 8_294_400 ||
            metadataLength is < 0 or > MetadataLimit || payloadLength is <= 0 or > PayloadLimit ||
            captureMicroseconds < 0 || encodeMicroseconds < 0 || displayGeneration is < 0 or > 1_000_000 || videoGeneration is < 0 or > 1_000_000)
            throw new InvalidDataException("Invalid binary media frame");
    }

    private static void Validate(MediaFrame frame) =>
        ValidateFields(frame.Codec, frame.Sequence, frame.Timestamp100Ns, frame.Width, frame.Height,
            frame.KeyFrame, frame.HardwareEncoded, frame.CaptureMicroseconds, frame.EncodeMicroseconds,
            frame.Metadata.Length, frame.Data.Length, frame.DisplayGeneration, frame.VideoGeneration, frame.HevcHdr);

    private const int CoalescedWriteLimit = 256 * 1024;

    public static async Task Write(Stream stream, MediaFrame frame, CancellationToken ct = default)
    {
        Validate(frame);
        // Coalesce header, metadata, and payload into one pooled write for typical frames.
        int prefix = HeaderSize + frame.Metadata.Length;
        int total = prefix + frame.Data.Length;
        int packed = total <= CoalescedWriteLimit ? total : prefix <= CoalescedWriteLimit ? prefix : HeaderSize;
        var buffer = ArrayPool<byte>.Shared.Rent(packed);
        try
        {
            WriteValidatedHeader(frame, buffer);
            if (packed >= prefix && frame.Metadata.Length > 0) frame.Metadata.CopyTo(buffer, HeaderSize);
            if (packed == total) frame.Data.CopyTo(buffer, prefix);
            await stream.WriteAsync(buffer.AsMemory(0, packed), ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: false); }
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
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8), (frame.KeyFrame ? 1u : 0) | (frame.HardwareEncoded ? 2u : 0) | (frame.HevcHdr ? 4u : 0));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(12), frame.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16), frame.Height);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(20), frame.Metadata.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24), frame.Data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28), frame.VideoGeneration);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(32), frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(40), frame.Timestamp100Ns);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(48), frame.CaptureMicroseconds);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(56), frame.EncodeMicroseconds);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(64), frame.DisplayGeneration);
    }

    public static Task<MediaFrame> Read(Stream stream, CancellationToken ct = default, bool displayGeneration = false, bool videoGeneration = false)
        => Read(stream, ct, displayGeneration, videoGeneration, null);

    internal static async Task<MediaFrame> Read(Stream stream, CancellationToken ct, bool displayGeneration, bool videoGeneration,
        Func<MediaFrame, CancellationToken, Task>? readLosslessBody, Action<int>? initialKeyProgress = null)
    {
        var header = ArrayPool<byte>.Shared.Rent(HeaderSize);
        ParsedHeader parsed;
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, HeaderSize), ct).ConfigureAwait(false);
            parsed = ReadParsedHeader(header, displayGeneration, videoGeneration);
        }
        finally { ArrayPool<byte>.Shared.Return(header); }
        byte[] metadata = parsed.MetadataLength == 0 ? [] : new byte[parsed.MetadataLength];
        byte[] data = new byte[parsed.PayloadLength];
        var frame = parsed.CreateFrame(metadata, data);
        if (readLosslessBody is not null && frame.Codec is (MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta))
        {
            await readLosslessBody(frame, ct).ConfigureAwait(false);
            return frame;
        }
        if (metadata.Length > 0) await stream.ReadExactlyAsync(metadata, ct).ConfigureAwait(false);
        if (initialKeyProgress is not null && frame is { Codec: MediaCodec.H264, KeyFrame: true } &&
            data.Length >= 64 * 1024)
        {
            int offset = 0;
            while (offset < data.Length)
            {
                int read = await stream.ReadAsync(data.AsMemory(offset), ct).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Incomplete AVC key frame");
                offset += read;
                initialKeyProgress(offset);
            }
        }
        else await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return frame;
    }

    internal static MediaFrame ReadDatagramFrame(ReadOnlySpan<byte> bytes, long sequence, bool displayGeneration, bool videoGeneration)
    {
        var parsed = ReadDatagramParsedHeader(bytes, sequence, bytes.Length, displayGeneration, videoGeneration);
        byte[] metadata = parsed.MetadataLength == 0 ? [] : bytes.Slice(HeaderSize, parsed.MetadataLength).ToArray();
        byte[] data = bytes.Slice(HeaderSize + parsed.MetadataLength, parsed.PayloadLength).ToArray();
        return parsed.CreateFrame(metadata, data);
    }

    internal static ParsedHeader ReadDatagramParsedHeader(ReadOnlySpan<byte> header, long sequence, int length,
        bool displayGeneration, bool videoGeneration)
    {
        var parsed = ReadParsedHeader(header, displayGeneration, videoGeneration);
        if (parsed.Sequence != sequence || HeaderSize + (long)parsed.MetadataLength + parsed.PayloadLength != length)
            throw new InvalidDataException("Datagram frame binding mismatch");
        return parsed;
    }

    private static ParsedHeader ReadParsedHeader(ReadOnlySpan<byte> header, bool displayGeneration, bool videoGeneration)
    {
        int video = BinaryPrimitives.ReadInt32LittleEndian(header[28..]);
        long display = BinaryPrimitives.ReadInt64LittleEndian(header[64..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) != 2 ||
            (videoGeneration ? video is < 1 or > 1_000_000 : video != 0) ||
            (displayGeneration ? display is < 1 or > 1_000_000 : display != 0))
            throw new InvalidDataException("Unknown binary media version/header");
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        int metadata = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        int payload = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        if ((flags & ~7u) != 0 || metadata < 0 || metadata > MetadataLimit || payload <= 0 || payload > PayloadLimit)
            throw new InvalidDataException("Binary media size/flags rejected");
        var codec = (MediaCodec)BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(header[32..]);
        long timestamp = BinaryPrimitives.ReadInt64LittleEndian(header[40..]);
        int width = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        bool keyFrame = (flags & 1) != 0;
        bool hardwareEncoded = (flags & 2) != 0;
        long captureUs = BinaryPrimitives.ReadInt64LittleEndian(header[48..]);
        long encodeUs = BinaryPrimitives.ReadInt64LittleEndian(header[56..]);
        // Reject invalid dimensions/codec before allocating payload.
        ValidateFields(codec, sequence, timestamp, width, height, keyFrame, hardwareEncoded, captureUs, encodeUs, metadata, payload, display, video, (flags & 4) != 0);
        return new ParsedHeader(codec, sequence, timestamp, width, height, keyFrame, hardwareEncoded, captureUs, encodeUs, display, video, metadata, payload, (flags & 4) != 0);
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
