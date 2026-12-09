using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

internal static class LosslessTcpWriteChecks
{
    public static async Task Run()
    {
        byte[] payload = new byte[5 * 64 * 1024 + 37];
        new Random(17).NextBytes(payload);
        var frame = new MediaFrame(MediaCodec.DeflateBgra, 1, 0, 640, 360, true, false, 0, 0, [1, 2], payload);
        using var slow = new DelayedStream(TimeSpan.FromMilliseconds(80));
        var channel = new TcpTlsVideoChannel(slow, false, false);
        await channel.WriteLossless(frame, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(3), default);
        slow.Position = 0;
        var received = await channel.Read(default);
        if (!received.Data.AsSpan().SequenceEqual(frame.Data) || !received.Metadata.AsSpan().SequenceEqual(frame.Metadata) ||
            received.Codec != frame.Codec || slow.Position != slow.Length)
            throw new InvalidOperationException("Chunked RGB writes must preserve the existing RDM2 frame.");

        using var stalled = new DelayedStream(Timeout.InfiniteTimeSpan);
        await ExpectTimeout(stalled, frame, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2), "write stalled");
        using var tooSlow = new DelayedStream(TimeSpan.FromMilliseconds(80));
        await ExpectTimeout(tooSlow, frame, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(420), "frame deadline");
        Console.WriteLine("PASS RGB TCP write progress, wire compatibility, inactivity and total deadlines");
    }

    static async Task ExpectTimeout(Stream stream, MediaFrame frame, TimeSpan idle, TimeSpan total, string reason)
    {
        try { await new TcpTlsVideoChannel(stream, false, false).WriteLossless(frame, idle, total, default); }
        catch (TimeoutException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException($"Expected RGB {reason}.");
    }

    sealed class DelayedStream(TimeSpan delay) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
