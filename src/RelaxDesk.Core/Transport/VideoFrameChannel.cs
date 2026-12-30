using System.Diagnostics;
using RelaxDesk.Core.Media;

namespace RelaxDesk.Core.Transport;

// Frame delivery stays independent of capture, encoding and presentation.
// The connection owns authentication, attachment and stream lifetime.
public interface IVideoFrameChannel
{
    string TransportName { get; }
    Task<MediaFrame> Read(CancellationToken cancellation);
    Task Write(MediaFrame frame, CancellationToken cancellation);
}

public sealed class TcpTlsVideoChannel(Stream stream, bool displayGeneration, bool videoGeneration) : IVideoFrameChannel
{
    private static readonly TimeSpan LosslessReadIdle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LosslessReadLimit = TimeSpan.FromSeconds(20);
    private int _readingLossless;
    internal bool ReadingLossless => Volatile.Read(ref _readingLossless) != 0;
    public string TransportName => "TCP/TLS";
    public Task<MediaFrame> Read(CancellationToken cancellation) =>
        MediaProtocol.Read(stream, cancellation, displayGeneration, videoGeneration, ReadLosslessBody);
    internal Task<MediaFrame> ReadInitialStandby(Action<int> progress) =>
        MediaProtocol.Read(stream, CancellationToken.None, displayGeneration, videoGeneration, ReadLosslessBody, progress);
    public Task Write(MediaFrame frame, CancellationToken cancellation) =>
        MediaProtocol.Write(stream, frame, cancellation);

    private async Task ReadLosslessBody(MediaFrame frame, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        long started = Stopwatch.GetTimestamp();
        Volatile.Write(ref _readingLossless, 1);
        try
        {
            await ReadPart(frame.Metadata).ConfigureAwait(false);
            await ReadPart(frame.Data).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _readingLossless, 0); }

        async Task ReadPart(Memory<byte> remaining)
        {
            while (!remaining.IsEmpty)
            {
                TimeSpan budget = LosslessReadLimit - Stopwatch.GetElapsedTime(started);
                if (budget <= TimeSpan.Zero) throw new IOException("RGB frame read deadline");
                bool totalDeadline = budget <= LosslessReadIdle;
                deadline.CancelAfter(totalDeadline ? budget : LosslessReadIdle);
                int read;
                try { read = await stream.ReadAsync(remaining, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
                { throw new IOException(totalDeadline ? "RGB frame read deadline" : "RGB frame read stalled", error); }
                if (read == 0) throw new EndOfStreamException("Incomplete RGB frame");
                remaining = remaining[read..];
            }
        }
    }

    // A full RGB frame can take several seconds on Wi-Fi. Keep the RDM2 frame
    // intact while letting forward progress reset the short write timeout.
    public async Task WriteLossless(MediaFrame frame, TimeSpan idleTimeout, TimeSpan frameTimeout, CancellationToken cancellation)
    {
        if (frame.Codec is not (MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta))
            throw new ArgumentException("Expected an RGB lossless frame", nameof(frame));
        if (idleTimeout <= TimeSpan.Zero || frameTimeout < idleTimeout)
            throw new ArgumentOutOfRangeException(nameof(frameTimeout));

        const int chunkSize = 64 * 1024;
        byte[] header = new byte[MediaProtocol.HeaderSize];
        MediaProtocol.WriteHeader(frame, header);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        long started = Stopwatch.GetTimestamp();
        int written = 0;

        async Task WriteChunks(ReadOnlyMemory<byte> data)
        {
            for (int offset = 0; offset < data.Length;)
            {
                cancellation.ThrowIfCancellationRequested();
                TimeSpan remaining = frameTimeout - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException($"RGB frame deadline after {written} bytes");
                bool frameDeadlineFirst = remaining <= idleTimeout;
                deadline.CancelAfter(frameDeadlineFirst ? remaining : idleTimeout);
                int length = Math.Min(chunkSize, data.Length - offset);
                try { await stream.WriteAsync(data.Slice(offset, length), deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
                {
                    string reason = frameDeadlineFirst ? "frame deadline" : "write stalled";
                    throw new TimeoutException($"RGB {reason} after {written} bytes", error);
                }
                offset += length;
                written += length;
            }
        }

        await WriteChunks(header).ConfigureAwait(false);
        await WriteChunks(frame.Metadata).ConfigureAwait(false);
        await WriteChunks(frame.Data).ConfigureAwait(false);
    }
}
