using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

/// <summary>One-way handoff from the initial QUIC control stream to its original authenticated TLS stream.</summary>
public sealed class ControlFallbackChannel(Stream primary, Stream standby, bool host, CancellationToken lifetime,
    Action? beforeHostCommit = null, Action? afterCommit = null, bool keepStandbyAlive = false,
    bool preserveInput = false)
{
    public const string Capability = "control-fallback-v1";
    public const string KeepAliveCapability = "control-standby-keepalive-v1";
    private static readonly Packet Request = new("control-fallback-request-v1", Sequence: 1);
    private static readonly Packet Ready = new("control-fallback-ready-v1", Sequence: 1);
    private static readonly Packet KeepAlive = new("control-standby-ping-v1");
    private readonly SemaphoreSlim _writer = new(1);
    private readonly TaskCompletionSource _fault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<Packet>? _standbyPacket;
    private bool _requestConsumed;
    private int _switched;
    private int _standbyLost;
    private readonly object _transition = new();
    private long _settingsAwaitingReply;
    private readonly Queue<Packet> _inputJournal = new();
    private long _lastInputDelivered, _lastInputSent, _lastInputAcknowledged;

    private static bool IsInput(Packet packet) => packet.Kind is "input" or "input-v2";
    private static Packet InputAck(long sequence) => new("control-input-ack-v1", Sequence: sequence);
    private Packet ReadyMarker(long sequence) => preserveInput ? Ready with { DisplayGeneration = sequence } : Ready;

    public bool UsesPrimary => Volatile.Read(ref _switched) == 0;

    // A confirmed video fallback on the same QUIC connection is an early
    // warning. Only the reader may consume Ready and commit the TLS handoff.
    internal bool RequestStandby()
    {
        lock (_transition)
            return !host && !preserveInput && UsesPrimary && !lifetime.IsCancellationRequested &&
                _settingsAwaitingReply == 0 && Volatile.Read(ref _standbyLost) == 0 &&
                Volatile.Read(ref _standbyPacket) is { IsCompleted: false } && _fault.TrySetResult();
    }

    // Terminal only. The QUIC endpoint may be torn down before its queued
    // writes reach the peer. Legacy viewers already watch the original TLS
    // stream and understand Ready followed by a normal terminal packet.
    public async Task<bool> TryEndOnStandby(Packet end, CancellationToken cancellation)
    {
        if (!host || !ConnectionRecovery.IsExplicitEnd(end)) throw new InvalidOperationException();
        await _writer.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _standbyLost) != 0) return false;
            if (UsesPrimary)
                await Wire.Write(standby, ReadyMarker(_lastInputDelivered), cancellation).ConfigureAwait(false);
            await Wire.Write(standby, end, cancellation).ConfigureAwait(false);
            Volatile.Write(ref _switched, 1);
            // A viewer racing the handoff may still send a fallback request.
            // Closing with unread data can reset TCP and discard the final packet.
            // Never process input after replacement. Allow bounded peer shutdown.
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            drain.CancelAfter(TimeSpan.FromMilliseconds(350));
            try
            {
                if (_standbyPacket is { IsCompleted: false } pending)
                {
                    try { await pending.WaitAsync(drain.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!drain.IsCancellationRequested) { }
                }
                byte[] scratch = new byte[2048];
                while (!drain.IsCancellationRequested &&
                    await standby.ReadAsync(scratch, drain.Token).ConfigureAwait(false) > 0) { }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
            return true;
        }
        finally { _writer.Release(); }
    }

    public async Task Write(Packet packet, CancellationToken cancellation)
    {
        await _writer.WaitAsync(cancellation).ConfigureAwait(false);
        bool waitForHandoff;
        lock (_transition)
        {
            waitForHandoff = !host && !preserveInput && UsesPrimary && _fault.Task.IsCompleted;
            if (!host && !waitForHandoff && UsesPrimary && packet.Kind == VideoSettingsProtocol.RequestKind)
                _settingsAwaitingReply = packet.Sequence;
        }
        if (waitForHandoff)
        {
            // Do not silently discard new commands, or block the reader's writer lock.
            _writer.Release();
            try { await _handoff.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation).ConfigureAwait(false); }
            catch (TimeoutException error) { throw new IOException("Control handoff timed out", error); }
            await _writer.WaitAsync(cancellation).ConfigureAwait(false);
        }
        try
        {
            if (!UsesPrimary)
            {
                await Wire.Write(standby, packet, cancellation).ConfigureAwait(false);
                return;
            }
            if (preserveInput && !host && IsInput(packet))
            {
                if (_inputJournal.Count >= 4096) throw new IOException("Unacknowledged control input limit reached");
                _inputJournal.Enqueue(packet);
                _lastInputSent = packet.Sequence;
                if (_inputJournal.Count >= 1024) _fault.TrySetResult();
            }
            if ((host || preserveInput) && _fault.Task.IsCompleted) return;
            using var budget = Volatile.Read(ref _standbyLost) == 0
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellation) : null;
            budget?.CancelAfter(TimeSpan.FromMilliseconds(1200));
            try { await Wire.Write(primary, packet, budget?.Token ?? cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) when (budget?.IsCancellationRequested == true &&
                !cancellation.IsCancellationRequested && !lifetime.IsCancellationRequested && Volatile.Read(ref _standbyLost) == 0)
            {
                // Leave time for the reader to switch before the outer control deadline.
                _fault.TrySetResult();
            }
            catch (Exception error) when (Volatile.Read(ref _standbyLost) == 0 && CanFallback(error, cancellation))
            {
                // The peer may already have received this packet. Never replay it.
                _fault.TrySetResult();
            }
        }
        finally { _writer.Release(); }
    }

    public async Task<Packet> Read(CancellationToken cancellation)
    {
        while (true)
        {
            var packet = await ReadNext(cancellation).ConfigureAwait(false);
            if (!host && VideoSettingsProtocol.IsState(packet.Kind))
            {
                lock (_transition)
                    if (_settingsAwaitingReply == packet.Sequence) _settingsAwaitingReply = 0;
            }
            if (!preserveInput) return packet;
            if (host)
            {
                if (IsInput(packet) && UsesPrimary) _lastInputDelivered = packet.Sequence;
                return packet;
            }
            if (packet.Kind != "control-input-ack-v1") return packet;
            await _writer.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (!UsesPrimary || packet != InputAck(packet.Sequence) || packet.Sequence <= _lastInputAcknowledged ||
                    packet.Sequence > _lastInputSent)
                    throw new InvalidDataException("Invalid QUIC control input acknowledgement");
                AcknowledgeInput(packet.Sequence);
            }
            finally { _writer.Release(); }
        }
    }

    private void AcknowledgeInput(long sequence)
    {
        _lastInputAcknowledged = sequence;
        while (_inputJournal.TryPeek(out var packet) && packet.Sequence <= sequence)
            _inputJournal.Dequeue();
    }

    private long ReadReady(Packet marker)
    {
        long sequence = marker.DisplayGeneration;
        if (marker != ReadyMarker(sequence) || sequence < 0)
            throw new InvalidDataException("Invalid Host control handoff marker");
        return sequence;
    }

    private async Task<Packet> ReadNext(CancellationToken cancellation)
    {
        if (!UsesPrimary) return await ReadStandby(cancellation).ConfigureAwait(false);
        // The Host calls Read again only after handling the previous packet.
        if (preserveInput && host && _lastInputDelivered > _lastInputAcknowledged)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try { await Write(InputAck(_lastInputDelivered), deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { _fault.TrySetResult(); }
            _lastInputAcknowledged = _lastInputDelivered;
        }
        if (Volatile.Read(ref _standbyLost) != 0) return await SessionControl.Read(primary, cancellation).ConfigureAwait(false);

        // A persistent read covers the handoff even if the primary socket still looks healthy.
        if (_standbyPacket is null)
        {
            _standbyPacket = ReadStandbyPacket(lifetime, idle: true);
            ObserveFault(_standbyPacket);
            if (!host && keepStandbyAlive) ObserveFault(MaintainStandby());
        }
        var incoming = SessionControl.Read(primary, cancellation);
        try
        {
            await Task.WhenAny(incoming, _standbyPacket, _fault.Task).WaitAsync(cancellation).ConfigureAwait(false);
            if (incoming.IsCompletedSuccessfully && ConnectionRecovery.IsExplicitEnd(incoming.Result))
                return incoming.Result;
            if (incoming.IsFaulted && !CanFallback(incoming.Exception!.GetBaseException(), cancellation))
                return await incoming.ConfigureAwait(false);
            if (!_fault.Task.IsCompleted && _standbyPacket.IsFaulted && CanFallback(_standbyPacket.Exception!.GetBaseException(), cancellation))
            {
                Volatile.Write(ref _standbyLost, 1);
                return await incoming.ConfigureAwait(false);
            }
            if (!_standbyPacket.IsCompleted && !_fault.Task.IsCompleted)
            {
                try { return await incoming.ConfigureAwait(false); }
                catch (Exception error) when (CanFallback(error, cancellation)) { _fault.TrySetResult(); }
            }

            long confirmedInput = 0;
            if (_standbyPacket.IsCompleted)
            {
                var marker = await _standbyPacket.ConfigureAwait(false);
                if (!host) confirmedInput = ReadReady(marker);
                else if (marker != Request) throw new InvalidDataException("Invalid control handoff marker");
                _requestConsumed = host;
            }
            else if (!host)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    await _writer.WaitAsync(deadline.Token).ConfigureAwait(false);
                    try { await Wire.Write(standby, Request, deadline.Token).ConfigureAwait(false); }
                    finally { _writer.Release(); }
                    confirmedInput = ReadReady(await _standbyPacket.WaitAsync(deadline.Token).ConfigureAwait(false));
                }
                catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
                { throw new IOException("Control handoff did not confirm the standby path", error); }
            }

            await _writer.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                if (host && !UsesPrimary) throw new OperationCanceledException(cancellation);
                primary.Dispose();
                if (host)
                {
                    if (!preserveInput) beforeHostCommit?.Invoke();
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await Wire.Write(standby, ReadyMarker(_lastInputDelivered), deadline.Token).ConfigureAwait(false);
                }
                else if (preserveInput)
                {
                    if (confirmedInput < _lastInputAcknowledged || confirmedInput > _lastInputSent)
                        throw new InvalidDataException("Invalid fallback input watermark");
                    AcknowledgeInput(confirmedInput);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    while (_inputJournal.TryDequeue(out var packet))
                        await Wire.Write(standby, packet, deadline.Token).ConfigureAwait(false);
                }
                Volatile.Write(ref _switched, 1);
                _handoff.TrySetResult();
                if (!preserveInput) afterCommit?.Invoke();
            }
            finally { _writer.Release(); }
            return await ReadStandby(cancellation).ConfigureAwait(false);
        }
        finally
        {
            // When the standby wins, observe any pending read on the retired stream.
            ObserveFault(incoming);
        }
    }

    private async Task MaintainStandby()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime).ConfigureAwait(false))
            {
                if (!UsesPrimary || _fault.Task.IsCompleted || Volatile.Read(ref _standbyLost) != 0) return;
                if (!await _writer.WaitAsync(0, lifetime).ConfigureAwait(false)) continue;
                try
                {
                    if (!UsesPrimary || _fault.Task.IsCompleted || Volatile.Read(ref _standbyLost) != 0) return;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await Wire.Write(standby, KeepAlive, deadline.Token).ConfigureAwait(false);
                }
                finally { _writer.Release(); }
            }
        }
        catch (Exception error) when (error is OperationCanceledException || CanFallback(error, lifetime))
        {
            if (!lifetime.IsCancellationRequested)
            {
                Volatile.Write(ref _standbyLost, 1);
                standby.Dispose();
            }
        }
    }

    private async Task<Packet> ReadStandbyPacket(CancellationToken cancellation, bool idle = false)
    {
        while (true)
        {
            var packet = idle
                ? await Wire.Read(standby, cancellation, 256 * 1024).ConfigureAwait(false)
                : await SessionControl.Read(standby, cancellation).ConfigureAwait(false);
            if (!host || !keepStandbyAlive || packet != KeepAlive) return packet;
        }
    }

    private async Task<Packet> ReadStandby(CancellationToken cancellation)
    {
        // The Host can commit before receiving a competing Viewer request.
        if (!host || _requestConsumed) _standbyPacket = null;
        Packet packet;
        try
        {
            packet = _standbyPacket is { } pending
                ? await pending.WaitAsync(SessionControl.SilenceTimeout, cancellation).ConfigureAwait(false)
                : await ReadStandbyPacket(cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException error) { throw new IOException("Standby control channel timed out", error); }
        _standbyPacket = null;
        bool consumeRequest = host && !_requestConsumed && packet == Request;
        _requestConsumed = true;
        if (consumeRequest) packet = await ReadStandbyPacket(cancellation).ConfigureAwait(false);
        if (packet.Kind == Request.Kind || packet.Kind == Ready.Kind) throw new InvalidDataException("Repeated control handoff marker");
        return packet;
    }

    private bool CanFallback(Exception error, CancellationToken cancellation) =>
        !cancellation.IsCancellationRequested && !lifetime.IsCancellationRequested &&
        (error is ObjectDisposedException || ConnectionRecovery.IsTransient(error));

    private static void ObserveFault(Task read) => _ = read.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
