namespace RelaxDesk.Core.Media;

// Runs under the session's existing settings lock or UI dispatcher. Only
// consecutive, active windows on the same path contribute to a suggestion.
public sealed class NetworkRefreshAdvisor(TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private ConnectionQualitySample? prior;
    private NetworkRefresh? direction;
    private double duration, cooldownUntil;
    private long offeredAt;
    private NetworkRefresh? offer;
    public NetworkRefresh? Offer => offer.HasValue && clock.GetElapsedTime(offeredAt).TotalSeconds < 20 ? offer : null;

    public void Dismiss()
    {
        offer = null;
        direction = null;
        duration = 0;
        cooldownUntil = (prior?.Seconds ?? 0) + 60;
    }

    public void Observe(ConnectionQualitySample sample, int gopSeconds)
    {
        var old = prior;
        if (!double.IsFinite(sample.Seconds) || !double.IsFinite(sample.RttMilliseconds) ||
            sample.RttMilliseconds <= 0 || sample.Frames < 0 || sample.MediaBytes < 0 || sample.ViewerDrops < 0)
        {
            Reset(null);
            return;
        }
        if (old is null || sample.TransportRevision != old.TransportRevision || sample.Relay != old.Relay ||
            sample.UsesDatagramVideo != old.UsesDatagramVideo || sample.Seconds <= old.Seconds ||
            sample.Seconds - old.Seconds > 6 || sample.Frames < old.Frames || sample.MediaBytes < old.MediaBytes ||
            sample.ViewerDrops < old.ViewerDrops)
        {
            Reset(sample);
            return;
        }
        double elapsed = sample.Seconds - old.Seconds;
        if (elapsed < 1) return;
        prior = sample;
        if (offer.HasValue && !Offer.HasValue) Dismiss();
        long frames = sample.Frames - old.Frames;
        long drops = sample.ViewerDrops - old.ViewerDrops;
        double loss = 0;
        if (sample.HostSend is { } send && old.HostSend is { } previous &&
            send.SentPackets > previous.SentPackets && send.EstimatedLostPackets >= previous.EstimatedLostPackets)
        {
            ulong packets = send.SentPackets - previous.SentPackets;
            if (packets >= 50) loss = (double)(send.EstimatedLostPackets - previous.EstimatedLostPackets) / packets;
        }
        bool pressure = sample.HostQueue is { } q && old.HostQueue is { } last &&
            (q.Dropped > last.Dropped || q.BackpressureMilliseconds - last.BackpressureMilliseconds >= 100 * elapsed);
        bool active = frames > 0 && sample.MediaBytes - old.MediaBytes >= 4096 * elapsed;
        bool weak = active && (loss >= .03 || sample.RttMilliseconds >= 220 ||
            sample.RttMilliseconds >= 110 && (pressure || drops >= frames * .05));
        bool good = active && frames >= 4 * elapsed && sample.RttMilliseconds <= 65 &&
            loss <= .005 && drops == 0 && !pressure;
        NetworkRefresh? next = weak && gopSeconds >= 30 ? NetworkRefresh.Weak :
            good && gopSeconds < 30 ? NetworkRefresh.Stable : null;
        if (next != direction)
        {
            direction = next;
            duration = 0;
            offer = null;
        }
        if (next is null || sample.Seconds < cooldownUntil) return;
        duration += elapsed;
        if (offer is null && duration >= (weak ? 12 : 30))
        {
            offer = next;
            offeredAt = clock.GetTimestamp();
        }
    }

    private void Reset(ConnectionQualitySample? sample)
    {
        prior = sample;
        duration = 0;
        offer = direction = null;
    }
}
