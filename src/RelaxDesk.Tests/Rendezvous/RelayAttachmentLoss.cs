using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

// Inject loss on the application side of native QUIC, without guessing encrypted packet sizes.
internal sealed class RelayAttachmentLoss(IQuicDatagrams inner, int dropRequests, int dropConfirmations) : IQuicDatagrams
{
    private int _requests, _confirmations;

    public Task<int> WaitForBudget(CancellationToken cancellation) => inner.WaitForBudget(cancellation);
    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        if (data.Length == 40 && data.Span.StartsWith("RQB1"u8) && ++_requests <= dropRequests)
            return ValueTask.CompletedTask;
        return inner.SendAsync(data, cancellation);
    }

    public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation)
    {
        while (true)
        {
            var data = await inner.ReceiveAsync(cancellation);
            if (data.Length != 8 || !data.Span.StartsWith("RQC1"u8) || ++_confirmations > dropConfirmations)
                return data;
        }
    }

    internal void Verify(string diagnostic)
    {
        int retries = Math.Min(2, dropRequests + dropConfirmations);
        var expected = dropConfirmations == 3 ? "stage=confirmation result=timeout" : "stage=media result=staged";
        if (_requests != retries + 1 || _confirmations != _requests - dropRequests ||
            !diagnostic.Contains(expected) || !diagnostic.Contains($" retries={retries} "))
            throw new IOException($"Unexpected attachment outcome requests={_requests} confirmations={_confirmations}");
        Console.WriteLine($"PASS attachment lost_requests={dropRequests} lost_confirmations={dropConfirmations} retries={retries}");
    }

    public void Dispose() => inner.Dispose();
}
