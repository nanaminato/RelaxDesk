using System.Net.WebSockets;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Core.Transport;

public enum RelayFailure { Closed, Unavailable, ConnectionFailed, Timeout }

public sealed class RelayTransportException(RelayFailure failure, Exception? cause = null)
    : IOException($"Relay transport failure: {failure}", cause)
{
    public RelayFailure Failure { get; } = failure;
}

// Converts binary WebSocket messages to an ordered stream, independent of message boundaries.
internal sealed class RelaySocketStream(WebSocket socket, Func<CancellationToken, Task>? beforeWrite = null) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return 0;
                if (result.MessageType != WebSocketMessageType.Binary) throw new IOException("Invalid relay data frame");
                if (result.Count > 0) return result.Count;
            }
        }
        catch (WebSocketException error) { throw new RelayTransportException(RelayFailure.Closed, error); }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            while (!buffer.IsEmpty)
            {
                int count = Math.Min(buffer.Length, DeviceRelayProtocol.BufferSize);
                if (beforeWrite is not null) await beforeWrite(cancellationToken).ConfigureAwait(false);
                await socket.SendAsync(buffer[..count], WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
                buffer = buffer[count..];
            }
        }
        catch (WebSocketException error) { throw new RelayTransportException(RelayFailure.Closed, error); }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing) socket.Dispose();
        base.Dispose(disposing);
    }
}
