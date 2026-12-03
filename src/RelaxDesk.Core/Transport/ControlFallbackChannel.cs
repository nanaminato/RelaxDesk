namespace RelaxDesk.Core;

/// <summary>One-way handoff from the initial QUIC control stream to its original authenticated TLS stream.</summary>
public sealed class ControlFallbackChannel(Stream primary, Stream standby, bool host, CancellationToken lifetime,
    Action? beforeHostCommit = null, Action? afterCommit = null, bool keepStandbyAlive = false)
{
    public const string Capability = "control-fallback-v1";
    public const string KeepAliveCapability = "control-standby-keepalive-v1";
    static readonly Packet Request = new("control-fallback-request-v1", Sequence: 1);
    static readonly Packet Ready = new("control-fallback-ready-v1", Sequence: 1);
    static readonly Packet KeepAlive = new("control-standby-ping-v1");
    readonly SemaphoreSlim writer = new(1);
    readonly TaskCompletionSource fault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<Packet>? standbyPacket;
    bool requestConsumed;
    int switched;
    int standbyLost;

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
            catch (Exception error) when (Volatile.Read(ref standbyLost) == 0 && CanFallback(error, cancellation))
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
        if (Volatile.Read(ref standbyLost) != 0) return await SessionControl.Read(primary, cancellation).ConfigureAwait(false);

        // A persistent read covers the handoff even if the primary socket still looks healthy.
        if (standbyPacket is null)
        {
            standbyPacket = ReadStandbyPacket(lifetime, idle: true);
            ObserveFault(standbyPacket);
            if (!host && keepStandbyAlive) ObserveFault(MaintainStandby());
        }
        var incoming = SessionControl.Read(primary, cancellation);
        try
        {
            await Task.WhenAny(incoming, standbyPacket, fault.Task).WaitAsync(cancellation).ConfigureAwait(false);
            if (incoming.IsFaulted && !CanFallback(incoming.Exception!.GetBaseException(), cancellation))
                return await incoming.ConfigureAwait(false);
            if (!fault.Task.IsCompleted && standbyPacket.IsFaulted && CanFallback(standbyPacket.Exception!.GetBaseException(), cancellation))
            {
                Volatile.Write(ref standbyLost, 1);
                return await incoming.ConfigureAwait(false);
            }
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
                try
                {
                    await writer.WaitAsync(deadline.Token).ConfigureAwait(false);
                    try { await Wire.Write(standby, Request, deadline.Token).ConfigureAwait(false); }
                    finally { writer.Release(); }
                    if (await standbyPacket.WaitAsync(deadline.Token).ConfigureAwait(false) != Ready)
                        throw new InvalidDataException("Invalid Host control handoff marker");
                }
                catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
                { throw new IOException("Control handoff did not confirm the standby path", error); }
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
                afterCommit?.Invoke();
            }
            finally { writer.Release(); }
            return await ReadStandby(cancellation).ConfigureAwait(false);
        }
        finally
        {
            // When the standby wins, observe any pending read on the retired stream.
            ObserveFault(incoming);
        }
    }

    async Task MaintainStandby()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime).ConfigureAwait(false))
            {
                if (!UsesPrimary || fault.Task.IsCompleted || Volatile.Read(ref standbyLost) != 0) return;
                if (!await writer.WaitAsync(0, lifetime).ConfigureAwait(false)) continue;
                try
                {
                    if (!UsesPrimary || fault.Task.IsCompleted || Volatile.Read(ref standbyLost) != 0) return;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await Wire.Write(standby, KeepAlive, deadline.Token).ConfigureAwait(false);
                }
                finally { writer.Release(); }
            }
        }
        catch (Exception error) when (error is OperationCanceledException || CanFallback(error, lifetime))
        {
            if (!lifetime.IsCancellationRequested)
            {
                Volatile.Write(ref standbyLost, 1);
                standby.Dispose();
            }
        }
    }

    async Task<Packet> ReadStandbyPacket(CancellationToken cancellation, bool idle = false)
    {
        while (true)
        {
            var packet = idle
                ? await Wire.Read(standby, cancellation, 256 * 1024).ConfigureAwait(false)
                : await SessionControl.Read(standby, cancellation).ConfigureAwait(false);
            if (!host || !keepStandbyAlive || packet != KeepAlive) return packet;
        }
    }

    async Task<Packet> ReadStandby(CancellationToken cancellation)
    {
        // The Host can commit before receiving a competing Viewer request.
        if (!host || requestConsumed) standbyPacket = null;
        Packet packet;
        try
        {
            packet = standbyPacket is { } pending
                ? await pending.WaitAsync(SessionControl.SilenceTimeout, cancellation).ConfigureAwait(false)
                : await ReadStandbyPacket(cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException error) { throw new IOException("Standby control channel timed out", error); }
        standbyPacket = null;
        bool consumeRequest = host && !requestConsumed && packet == Request;
        requestConsumed = true;
        if (consumeRequest) packet = await ReadStandbyPacket(cancellation).ConfigureAwait(false);
        if (packet.Kind == Request.Kind || packet.Kind == Ready.Kind) throw new InvalidDataException("Repeated control handoff marker");
        return packet;
    }

    bool CanFallback(Exception error, CancellationToken cancellation) =>
        !cancellation.IsCancellationRequested && !lifetime.IsCancellationRequested &&
        (error is ObjectDisposedException || ConnectionRecovery.IsTransient(error));

    static void ObserveFault(Task read) => _ = read.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
