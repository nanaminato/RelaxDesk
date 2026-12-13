using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

// The Android writer renumbers packets. Keep the probe identity from the queue
// alongside the wire sequence rather than comparing counters from different domains.
internal sealed class AndroidVideoRecovery
{
    readonly VideoStallRecovery stall = new();
    long lastVideoSequence;
    public long LastSequence => Interlocked.Read(ref lastVideoSequence);
    public long ReceivedFrames => Interlocked.Read(ref received);
    public static NetworkMode SelectNetwork(NetworkMode preference, bool preferTcp) =>
        preference == NetworkMode.Auto && preferTcp ? NetworkMode.Tcp : preference;
    public void ObserveFrame(long sequence) => Interlocked.Exchange(ref lastVideoSequence, sequence);
    long received, shown, input;
    long resetAfter, resetBaseline, resetShown;
    long pendingReset = -1;
    int active, ready;
    public bool CanSendInput => Volatile.Read(ref active) != 0 && Volatile.Read(ref ready) != 0;
    public void Received() => Interlocked.Increment(ref received);
    public void Input() => Interlocked.Increment(ref input);
    public void Presented()
    {
        Interlocked.Increment(ref shown);
        Volatile.Write(ref ready, 1);
    }

    public void SetSurface(bool attached)
    {
        Volatile.Write(ref active, 0);
        Volatile.Write(ref ready, 0);
        Interlocked.Exchange(ref pendingReset, -1);
        stall.CancelProbe();
        if (attached) Volatile.Write(ref active, 1);
    }

    public void CancelProbe() => stall.CancelProbe();
    public bool Reply(long queuedSequence, long now, bool backlog, long written = 0) =>
        stall.Acknowledge(queuedSequence, now, backlog, written > Interlocked.Read(ref lastVideoSequence));

    public VideoStallAction Poll(long now, long sequence, bool routePending, bool lossless)
    {
        long rx = Interlocked.Read(ref received), output = Interlocked.Read(ref shown);
        bool enabled = CanSendInput && !routePending;
        var action = stall.Poll(now, enabled, rx, output, Interlocked.Read(ref input), sequence);
        if (!enabled || output != resetShown)
        {
            resetAfter = 0;
            Interlocked.Exchange(ref pendingReset, -1);
        }
        if (action == VideoStallAction.Refresh && !lossless)
        {
            resetAfter = now + 1000;
            resetBaseline = rx;
            resetShown = output;
        }
        else if (resetAfter != 0 && now >= resetAfter)
        {
            // Give an IDR a chance first. Never reset a decoder for a silent link.
            if (now < resetAfter + 3000 && rx >= resetBaseline + 2)
                Interlocked.Exchange(ref pendingReset, output);
            resetAfter = 0;
        }
        return action;
    }

    public bool TakeDecoderReset() => Interlocked.Exchange(ref pendingReset, -1) == Interlocked.Read(ref shown) && CanSendInput;
    public string Report => stall.Report(Interlocked.Read(ref received), Interlocked.Read(ref shown));
}
