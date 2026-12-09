using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Transport;

/// <summary>Commits a previously authenticated direct stream while keeping Relay available as standby.</summary>
public sealed class DirectControlMigration(Stream relay, Stream direct, bool host, CancellationToken lifetime,
    Action? releaseHostInput = null, Action? pathChanged = null)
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
    private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _offered, _accepted;
    private ControlFallbackChannel? _active;

    public bool UsesDirect => Volatile.Read(ref _active)?.UsesPrimary == true;

    public static bool IsTicket(Packet packet, string kind) => packet.Text is { Length: 64 } ticket &&
        ticket.All(char.IsAsciiHexDigit) && packet == new Packet(kind, 1, Text: ticket);

    public async Task OfferAfterFirstFrame(CancellationToken ct)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!host || _offered) throw new InvalidOperationException("Unexpected direct control offer");
            await WriteMarker(Offer, ct).ConfigureAwait(false);
            _offered = true;
        }
        finally { _writer.Release(); }
    }

    public async Task Write(Packet packet, CancellationToken ct)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active is null && (host || !_accepted))
            {
                await Wire.Write(relay, packet, ct).ConfigureAwait(false);
                return;
            }
        }
        finally { _writer.Release(); }

        try { await _committed.Task.WaitAsync(PrepareLimit, ct).ConfigureAwait(false); }
        catch (TimeoutException error) { throw new IOException("Direct control migration was not committed", error); }
        await _active!.Write(packet, ct).ConfigureAwait(false);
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
                    case false when !_accepted && packet == Offer:
                        await WriteMarker(Accept, ct).ConfigureAwait(false);
                        _accepted = true;
                        continue;
                    case true when _offered && packet == Accept:
                        releaseHostInput?.Invoke();
                        await WriteMarker(Commit, ct).ConfigureAwait(false);
                        break;
                    default:
                    {
                        if (host || !_accepted || packet != Commit)
                            throw new InvalidDataException("Invalid direct control handoff marker");
                        break;
                    }
                }

                Volatile.Write(ref _active, new ControlFallbackChannel(direct, relay, host, lifetime,
                    releaseHostInput, pathChanged, keepStandbyAlive: true));
                _committed.TrySetResult();
                pathChanged?.Invoke();
            }
            finally { _writer.Release(); }
        }
        return await _active!.Read(ct).ConfigureAwait(false);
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
