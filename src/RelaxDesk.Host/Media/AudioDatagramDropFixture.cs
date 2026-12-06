#if RELAXDESK_AUDIO_ACCEPTANCE
using RelaxDesk.Core;

namespace RelaxDesk.Host;

// The caller wraps only audio sends. The live QUIC transport retains ownership
// of the shared connection and continues to carry all the other channels.
internal sealed class AudioDatagramDropFixture(IQuicDatagrams connection, string marker, Action<string> log) : IQuicDatagrams
{
    int dropping;

    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        int active = File.Exists(marker) ? 1 : 0;
        if (Interlocked.Exchange(ref dropping, active) != active)
            log($"audio_acceptance_drop active={active}");
        return active == 1 ? ValueTask.CompletedTask : connection.SendAsync(data, cancellation);
    }

    public Task<int> WaitForBudget(CancellationToken cancellation) => connection.WaitForBudget(cancellation);

    public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation) => connection.ReceiveAsync(cancellation);

    public void Dispose() { }
}
#endif
