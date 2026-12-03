using System.Net.Sockets;

namespace RelaxDesk.Core;

/// <summary>One-way handoff from the initial QUIC control stream to its original authenticated TLS stream.</summary>
public sealed class ControlFallbackChannel(Stream primary, Stream standby, bool host, CancellationToken lifetime,
    Action? beforeHostCommit = null)
{
    public const string Capability = "control-fallback-v1";
    static readonly Packet Request = new("control-fallback-request-v1", Sequence: 1);
    static readonly Packet Ready = new("control-fallback-ready-v1", Sequence: 1);
    readonly SemaphoreSlim writer = new(1);
    readonly TaskCompletionSource fault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Packet>? standbyPacket;
    bool requestConsumed;
    int switched;

    public bool UsesPrimary => Volatile.Read(ref switched) == 0;

    public async Task Write(Packet packet, CancellationToken cancellation)
    {
        await writer.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!UsesPrimary)
            {
                await Wire.Write(standby, packet, cancellation).ConfigureAwait(false);
                return;
            }
            if (fault.Task.IsCompleted) return;
            try { await Wire.Write(primary, packet, cancellation).ConfigureAwait(false); }
            catch (Exception error) when (CanFallback(error, cancellation))
            {
                // The peer may already have received this packet. Never replay it.
                fault.TrySetResult();
            }
        }
        finally { writer.Release(); }
    }

    public async Task<Packet> Read(CancellationToken cancellation)
    {
        if (!UsesPrimary) return await ReadStandby(cancellation).ConfigureAwait(false);

        // A persistent read covers the handoff even if the primary socket still looks healthy.
        standbyPacket ??= Wire.Read(standby, lifetime, 256 * 1024);
        var incoming = SessionControl.Read(primary, cancellation);
        try
        {
            await Task.WhenAny(incoming, standbyPacket, fault.Task).WaitAsync(cancellation).ConfigureAwait(false);
            if (incoming.IsFaulted && !CanFallback(incoming.Exception!.GetBaseException(), cancellation))
                return await incoming.ConfigureAwait(false);
            if (!standbyPacket.IsCompleted && !fault.Task.IsCompleted)
            {
                try { return await incoming.ConfigureAwait(false); }
                catch (Exception error) when (CanFallback(error, cancellation)) { fault.TrySetResult(); }
            }

            if (standbyPacket.IsCompleted)
            {
                var marker = await standbyPacket.ConfigureAwait(false);
                if (marker != (host ? Request : Ready)) throw new InvalidDataException("Invalid control handoff marker");
                requestConsumed = host;
            }
            else if (!host)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                await writer.WaitAsync(deadline.Token).ConfigureAwait(false);
                try { await Wire.Write(standby, Request, deadline.Token).ConfigureAwait(false); }
                finally { writer.Release(); }
                if (await standbyPacket.WaitAsync(deadline.Token).ConfigureAwait(false) != Ready)
                    throw new InvalidDataException("Invalid Host control handoff marker");
            }

            await writer.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                primary.Dispose();
                if (host)
                {
                    beforeHostCommit?.Invoke();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await Wire.Write(standby, Ready, deadline.Token).ConfigureAwait(false);
                }
                Volatile.Write(ref switched, 1);
            }
            finally { writer.Release(); }
            return await ReadStandby(cancellation).ConfigureAwait(false);
        }
        finally
        {
            // When the standby wins, observe any pending read on the retired stream.
            _ = incoming.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    async Task<Packet> ReadStandby(CancellationToken cancellation)
    {
        // The Host can commit before receiving a competing Viewer request.
        if (!host || requestConsumed) standbyPacket = null;
        var packet = standbyPacket is { } pending
            ? await pending.WaitAsync(SessionControl.SilenceTimeout, cancellation).ConfigureAwait(false)
            : await SessionControl.Read(standby, cancellation).ConfigureAwait(false);
        standbyPacket = null;
        bool consumeRequest = host && !requestConsumed && packet == Request;
        requestConsumed = true;
        if (consumeRequest) return await SessionControl.Read(standby, cancellation).ConfigureAwait(false);
        if (packet.Kind == Request.Kind || packet.Kind == Ready.Kind) throw new InvalidDataException("Repeated control handoff marker");
        return packet;
    }

    bool CanFallback(Exception error, CancellationToken cancellation) =>
        !cancellation.IsCancellationRequested && !lifetime.IsCancellationRequested &&
        error is IOException or SocketException or ObjectDisposedException;
}
