using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

/// <summary>Commits a previously authenticated direct stream while retaining the original control stream as standby.</summary>
public sealed class DirectControlMigration(Stream relay, Stream? direct, bool host, CancellationToken lifetime,
    Action? releaseHostInput = null, Action? pathChanged = null, bool preserveInputOnPromotion = false,
    Action? promotionCommitted = null, ControlFallbackChannel? initialChannel = null)
{
    public const string Capability = "direct-control-migration-v1";
    public const string SelectKind = "direct-control-select-v1";
    public const string TicketKind = "direct-control-ticket-v1";
    public const string BindKind = "direct-control-bind-v1";
    public const string BoundKind = "direct-control-bound-v1";
    public const string PreparedKind = "direct-control-prepared-v1";
    public static readonly TimeSpan PrepareLimit = TimeSpan.FromSeconds(5);
    private static readonly Packet Offer = new("direct-control-offer-v1", 1);
    private static readonly Packet Accept = new("direct-control-accept-v1", 1);
    private static readonly Packet Commit = new("direct-control-commit-v1", 1);
    private readonly SemaphoreSlim _writer = new(1);
    private TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _offered, _accepted;
    private Stream? _direct = direct;
    private ControlFallbackChannel? _active = initialChannel;
    internal ControlFallbackChannel? ActiveChannel => Volatile.Read(ref _active);

    public bool UsesDirect => Volatile.Read(ref _active)?.UsesPrimary == true;
    public bool CanStage => ActiveChannel is null && !Volatile.Read(ref _offered) && !Volatile.Read(ref _accepted);

    public void Stage(Stream stream)
    {
        if (!CanStage) throw new InvalidOperationException("Control migration already started");
        Volatile.Write(ref _direct, stream);
    }

    public static bool IsTicket(Packet packet, string kind) => packet.Text is { Length: 64 } ticket &&
        ticket.All(char.IsAsciiHexDigit) && packet == new Packet(kind, 1, Text: ticket);

    public async Task OfferAfterFirstFrame(CancellationToken ct)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!host || _offered || _direct is null) throw new InvalidOperationException("Unexpected direct control offer");
            await WriteMarker(Offer, ct).ConfigureAwait(false);
            _offered = true;
        }
        finally { _writer.Release(); }
    }

    public async Task Write(Packet packet, CancellationToken ct)
    {
        while (true)
        {
            Task committed;
            await _writer.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_active is { } active)
                {
                    await active.Write(packet, ct).ConfigureAwait(false);
                    return;
                }
                if (host || !_accepted)
                {
                    await Wire.Write(relay, packet, ct).ConfigureAwait(false);
                    return;
                }
                committed = _committed.Task;
            }
            finally { _writer.Release(); }
            try { await committed.WaitAsync(PrepareLimit, ct).ConfigureAwait(false); }
            catch (TimeoutException error) { throw new IOException("Direct control migration was not committed", error); }
        }
    }

    public async Task<Packet> Read(CancellationToken ct)
    {
        while (Volatile.Read(ref _active) is null)
        {
            var packet = await SessionControl.Read(relay, ct, _accepted ? PrepareLimit : null).ConfigureAwait(false);
            if (packet.Kind != Offer.Kind && packet.Kind != Accept.Kind && packet.Kind != Commit.Kind) return packet;

            await _writer.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                switch (host)
                {
                    case false when !_accepted && Volatile.Read(ref _direct) is not null && packet == Offer:
                        await WriteMarker(Accept, ct).ConfigureAwait(false);
                        _accepted = true;
                        continue;
                    case true when _offered && packet == Accept:
                        if (!preserveInputOnPromotion) releaseHostInput?.Invoke();
                        await WriteMarker(Commit, ct).ConfigureAwait(false);
                        break;
                    default:
                    {
                        if (host || !_accepted || packet != Commit)
                            throw new InvalidDataException("Invalid direct control handoff marker");
                        break;
                    }
                }

                Volatile.Write(ref _active, new ControlFallbackChannel(_direct!, relay, host, lifetime,
                    releaseHostInput, pathChanged, keepStandbyAlive: true, preserveInput: preserveInputOnPromotion));
                promotionCommitted?.Invoke();
                _committed.TrySetResult();
                if (!preserveInputOnPromotion) pathChanged?.Invoke();
            }
            finally { _writer.Release(); }
        }
        var active = _active!;
        var next = await active.Read(ct).ConfigureAwait(false);
        if (preserveInputOnPromotion && !active.UsesPrimary)
        {
            await _writer.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _direct = null;
                Volatile.Write(ref _active, null);
                Volatile.Write(ref _accepted, false);
                Volatile.Write(ref _offered, false);
            }
            finally { _writer.Release(); }
        }
        return next;
    }

    private async Task WriteMarker(Packet marker, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(PrepareLimit);
        try { await Wire.Write(relay, marker, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        { throw new IOException("Direct control handoff marker timed out", error); }
    }
}
