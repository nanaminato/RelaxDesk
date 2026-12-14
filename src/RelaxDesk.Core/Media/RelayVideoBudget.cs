namespace RelaxDesk.Core.Media;

// A temporary path budget. Never persist these recommendations as user preferences.
public sealed class RelayVideoBudget
{
    public const string Progress = "relay-video-progress-v1";
    ConnectionQualitySample? previous;
    double floorRtt = double.PositiveInfinity;
    double lastChange = double.NegativeInfinity;
    int healthy;
    public double DeliveredBitsPerSecond { get; private set; }

    public static bool PublicPeer(System.Net.IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal) return false;
        var ip = address.GetAddressBytes();
        return ip.Length == 16 ? (ip[0] & 0xfe) != 0xfc :
            ip is not ([10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..] or [169, 254, ..]);
    }

    public static VideoSettings Initial(VideoSettings ceiling) =>
        Limit(ceiling, Math.Min(ceiling.Bitrate, 1_500_000));

    static VideoSettings Limit(VideoSettings ceiling, int rate)
    {
        int cap = rate switch { < 3_000_000 => 720, < 6_000_000 => 1080, < 12_000_000 => 1440, _ => int.MaxValue };
        int fps = rate switch { < 900_000 => 12, < 1_400_000 => 15, < 2_500_000 => 20, _ => 30 };
        return ceiling with
        {
            Bitrate = Math.Min(rate, ceiling.Bitrate),
            FramesPerSecond = Math.Min(fps, ceiling.FramesPerSecond),
            MaximumHeight = cap < (ceiling.MaximumHeight ?? int.MaxValue) ? cap : ceiling.MaximumHeight
        };
    }

    public VideoSettings? Observe(ConnectionQualitySample sample, VideoSettings current, VideoSettings ceiling)
    {
        var prior = previous;
        previous = sample;
        if (prior is null || prior.TransportRevision != sample.TransportRevision ||
            sample.Seconds - prior.Seconds is < 0.5 or > 12 ||
            sample.MediaBytes < prior.MediaBytes || sample.Frames < prior.Frames)
        {
            floorRtt = sample.RttMilliseconds > 0 ? sample.RttMilliseconds : double.PositiveInfinity;
            healthy = 0;
            DeliveredBitsPerSecond = 0;
            return null;
        }
        double elapsed = sample.Seconds - prior.Seconds;
        double delivered = (sample.MediaBytes - prior.MediaBytes) * 8d / elapsed;
        double fps = (sample.Frames - prior.Frames) / elapsed;
        if (sample.RttMilliseconds > 0) floorRtt = Math.Min(floorRtt, sample.RttMilliseconds);
        bool queued = sample.HostQueue is { } q && prior.HostQueue is { } old &&
            (q.Dropped > old.Dropped || q.BackpressureMilliseconds - old.BackpressureMilliseconds > elapsed * 150);
        bool late = sample.RttMilliseconds > floorRtt + Math.Max(90, floorRtt);
        if (delivered > 0)
            DeliveredBitsPerSecond = DeliveredBitsPerSecond == 0 ? delivered : 0.6 * delivered + 0.4 * DeliveredBitsPerSecond;
        bool saturated = delivered > 0 && delivered < current.Bitrate * 0.82 && fps < current.FramesPerSecond * 0.7 &&
            delivered > 300_000;
        int rate = current.Bitrate;
        if (queued || late || saturated || sample.ViewerDrops > prior.ViewerDrops + 2)
        {
            healthy = 0;
            if (sample.Seconds - lastChange < 3) return null;
            double estimate = delivered > 0 ? Math.Min(delivered, DeliveredBitsPerSecond) * 0.78 : rate * 0.6;
            rate = Math.Min(rate, Math.Max(450_000, (int)Math.Min(rate * 0.75, estimate)));
        }
        else
        {
            if (fps < 5 || delivered <= 0 || sample.RttMilliseconds <= 0) { healthy = 0; return null; }
            if (++healthy < 2 || sample.Seconds - lastChange < 6) return null;
            // A capped stream cannot measure spare capacity without probing.
            rate = Math.Min(ceiling.Bitrate, rate + Math.Max(250_000, rate / 2));
        }
        var target = Limit(ceiling with { Generation = current.Generation }, Math.Min(rate, ceiling.Bitrate));
        if (target == current) return null;
        lastChange = sample.Seconds;
        healthy = 0;
        return target;
    }

    public static TimeSpan WriteLimit(int bytes, bool reliableKeyFrame)
        => TimeSpan.FromMilliseconds(reliableKeyFrame
            ? Math.Clamp(800 + bytes * 8L / 800, 2000, 4500) : 2000);
}

// A WebSocket write may finish long before the Viewer drains the relay.
// Gate capture, never discard an encoded reference frame. Allow a probe
// after 500 ms so a lost report cannot deadlock a quiet session.
public sealed class RelayFrameWindow
{
    long received, reportAt, probeAt;
    public void Report(long sequence, long now)
    {
        if (sequence <= Interlocked.Read(ref received)) return;
        Interlocked.Exchange(ref received, sequence);
        Interlocked.Exchange(ref reportAt, now);
    }

    public bool Wait(long sent, long now)
    {
        long ack = Interlocked.Read(ref received);
        if (ack <= 0 || sent - ack < 4 || now - Interlocked.Read(ref reportAt) > 5000) return false;
        if (now - Math.Max(probeAt, Interlocked.Read(ref reportAt)) < 500) return true;
        probeAt = now;
        return false;
    }
}
