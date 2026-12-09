using System.Net.Sockets;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

internal sealed class TcpVideoStandbyWriter(Stream stream)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _writer = new(1);

    public async Task Write(Packet packet, CancellationToken cancellation)
    {
        await _writer.WaitAsync(cancellation).ConfigureAwait(false);
        try { await Wire.Write(stream, packet, cancellation).ConfigureAwait(false); }
        finally { _writer.Release(); }
    }

    public async Task KeepAlive(CancellationToken cancellation)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                await Write(new(TcpVideoFallbackProtocol.KeepAlive), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Do not leave a partially written packet on the standby stream.
            if (!cancellation.IsCancellationRequested) stream.Dispose();
        }
    }
}
