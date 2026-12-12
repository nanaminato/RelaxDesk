using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

public static class TcpVideoRebindProtocol
{
    public const string Capability = "tcp-video-rebind-v1";
    public const string Offer = "tcp-video-offer-v1";
}

// One authenticated replacement per connection. Only the receive worker commits a switch.
internal sealed class ReplaceableTcpVideo(IVideoFrameChannel initial, Action retire) : IVideoFrameChannel
{
    private readonly TaskCompletionSource<IVideoFrameChannel> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IVideoFrameChannel? _replacement;
    private long _lastSequence;
    private long _requested;
    public string TransportName => initial.TransportName;
    public int Revision => Volatile.Read(ref _replacement) is null ? 0 : 1;
    public bool Request(long sequence) => sequence > 0 && Interlocked.CompareExchange(ref _requested, sequence, 0) == 0;
    public bool Accept(Packet packet) => packet.Sequence > 0 && packet.Text is { Length: 64 } ticket &&
        ticket.All(char.IsAsciiHexDigit) && packet == new Packet(TcpVideoRebindProtocol.Offer, packet.Sequence, Text: ticket) &&
        Interlocked.CompareExchange(ref _requested, -1, packet.Sequence) == packet.Sequence;
    public void Publish(IVideoFrameChannel next) => _ready.SetResult(next);
    public Task Write(MediaFrame frame, CancellationToken cancellation) => throw new NotSupportedException();

    public async Task<MediaFrame> Read(CancellationToken cancellation)
    {
        if (_replacement is not null) return await _replacement.Read(cancellation);
        if (!_ready.Task.IsCompleted)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var old = initial.Read(stop.Token);
            await Task.WhenAny(old, _ready.Task);
            if (!_ready.Task.IsCompleted)
            {
                var frame = await old;
                _lastSequence = frame.Sequence;
                return frame;
            }
            stop.Cancel();
            try { await old; }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
        var next = await _ready.Task;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        MediaFrame first;
        try { first = await next.Read(deadline.Token); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        { throw new IOException("Timed out waiting for replacement video", error); }
        if (first.Sequence <= _lastSequence || !MediaProtocol.CanStartPath(first))
            throw new InvalidDataException("Invalid replacement video boundary");
        retire();
        Volatile.Write(ref _replacement, next);
        return first;
    }
}
