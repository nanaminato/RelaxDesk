#if RELAXDESK_AUDIO_ACCEPTANCE
using RelaxDesk.Core;

namespace RelaxDesk.Host;

// The caller wraps only audio sends. The live QUIC transport retains ownership
// of the shared connection and continues to carry all the other channels.
internal sealed class AudioDatagramDropFixture(IQuicDatagrams connection, string marker) : IQuicDatagrams
{
    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return File.Exists(marker) ? ValueTask.CompletedTask : connection.SendAsync(data, cancellation);
    }

    public Task<int> WaitForBudget(CancellationToken cancellation) => connection.WaitForBudget(cancellation);

    public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation) => connection.ReceiveAsync(cancellation);

    public void Dispose() { }
}
#endif
