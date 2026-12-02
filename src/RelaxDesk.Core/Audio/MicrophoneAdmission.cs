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
            var deadline = time.GetUtcNow() + AttachWindow;
            return active = new(scope, deadline);
        }
    }

    public bool TryAttach(MicrophoneOffer offer, MicrophoneScope authenticatedScope, string? ticket)
    {
        lock (sync)
            return ReferenceEquals(active, offer) && offer.Scope == authenticatedScope &&
                offer.TryAttach(ticket, time.GetUtcNow());
    }

    public bool CanWrite(MicrophoneOffer offer, MicrophoneScope currentTarget)
    {
        lock (sync)
            return ReferenceEquals(active, offer) && offer.Scope == currentTarget && offer.Attached;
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
    public MicrophoneScope Scope { get; }
    public Guid Epoch { get; } = Guid.NewGuid();
    public DateTimeOffset ExpiresAt { get; }
    public string Ticket => ticket.Value;
    internal bool Attached { get; private set; }
    internal bool Revoked { get; private set; }

    internal MicrophoneOffer(MicrophoneScope scope, DateTimeOffset deadline)
    {
        Scope = scope;
        ExpiresAt = deadline;
        ticket = new(deadline);
    }

    internal bool TryAttach(string? supplied, DateTimeOffset now)
    {
        if (Revoked || !ticket.Consume(supplied, now)) return false;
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
