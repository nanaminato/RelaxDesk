namespace RelaxDesk.Core;

// Every identity in this scope comes from Host-side authenticated session state
// and a local Windows token. A Viewer never supplies the SID or logon LUID.
public sealed record MicrophoneScope(Guid ControlSession, uint WindowsSession, string UserSid, long LogonId)
{
    internal bool Valid => ControlSession != Guid.Empty && WindowsSession is > 0 and < uint.MaxValue &&
        !string.IsNullOrWhiteSpace(UserSid) && LogonId != 0;
}

// Tracks local consent and a single authenticated transport for one capture
// epoch. The endpoint still has to independently enforce reader isolation.
public sealed class MicrophoneAdmission(TimeProvider? clock = null)
{
    readonly object sync = new();
    readonly TimeProvider time = clock ?? TimeProvider.System;
    static readonly TimeSpan AttachWindow = TimeSpan.FromSeconds(8);
    MicrophoneOffer? active;

    public MicrophoneOffer? Offer(MicrophoneScope scope, bool hostApproved, bool viewerStarted)
    {
        if (!scope.Valid || !hostApproved || !viewerStarted) return null;
        lock (sync)
        {
            if (active is not null) return null;
            return active = new(scope, time, AttachWindow);
        }
    }

    public bool TryAttach(MicrophoneOffer offer, MicrophoneScope authenticatedScope, string? ticket)
    {
        lock (sync)
            return ReferenceEquals(active, offer) && offer.Scope == authenticatedScope &&
                offer.TryAttach(ticket);
    }

    public bool CanPublish(MicrophoneOffer offer, MicrophoneScope? currentTarget)
    {
        lock (sync)
        {
            if (!ReferenceEquals(active, offer)) return false;
            if (offer.Scope != currentTarget) offer.Revoke();
            return offer.CanAttach();
        }
    }

    public bool CanWrite(MicrophoneOffer offer, MicrophoneScope? currentTarget)
    {
        lock (sync)
        {
            if (!ReferenceEquals(active, offer)) return false;
            // A desktop or logon that disappears and returns needs fresh consent.
            if (offer.Scope != currentTarget) offer.Revoke();
            return offer.Attached;
        }
    }

    // Keep the slot reserved until its worker drains, so its final silence
    // cannot be applied to a replacement owner of the same endpoint.
    public void Revoke(MicrophoneOffer offer)
    {
        lock (sync)
        {
            if (!ReferenceEquals(active, offer)) return;
            offer.Revoke();
        }
    }

    public bool Release(MicrophoneOffer offer)
    {
        lock (sync)
        {
            if (!ReferenceEquals(active, offer) || !offer.Revoked) return false;
            active = null;
            return true;
        }
    }
}

public sealed class MicrophoneOffer
{
    readonly SessionTicket ticket;
    readonly TimeProvider clock;
    readonly long created;
    readonly TimeSpan window;
    public MicrophoneScope Scope { get; }
    public Guid Epoch { get; } = Guid.NewGuid();
    public TimeSpan Remaining => window - clock.GetElapsedTime(created);
    public string Ticket => ticket.Value;
    internal bool Attached { get; private set; }
    internal bool Revoked { get; private set; }

    internal MicrophoneOffer(MicrophoneScope scope, TimeProvider clock, TimeSpan window)
    {
        Scope = scope;
        this.clock = clock;
        this.window = window;
        created = clock.GetTimestamp();
        // The monotonic deadline lives here; SessionTicket owns one-use validation.
        ticket = new(DateTimeOffset.MaxValue);
    }

    internal bool CanAttach()
    {
        if (Attached || Revoked) return false;
        var remaining = Remaining;
        if (remaining > TimeSpan.Zero && remaining <= window) return true;
        Revoke();
        return false;
    }

    internal bool TryAttach(string? supplied)
    {
        if (!CanAttach() || !ticket.Consume(supplied, DateTimeOffset.UnixEpoch)) return false;
        Attached = true;
        return true;
    }

    internal void Revoke()
    {
        Attached = false;
        Revoked = true;
    }

    public override string ToString() => $"Microphone offer {Epoch}";
}
