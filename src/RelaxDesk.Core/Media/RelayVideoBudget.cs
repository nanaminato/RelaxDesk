namespace RelaxDesk.Core.Media;

// A temporary path budget. Never persist these recommendations as user preferences.
public sealed class RelayVideoBudget
{
    readonly TimeProvider clock;
    readonly long connectedAt;
    public bool StartupPending { get; private set; }

    public RelayVideoBudget(TimeProvider? time = null, bool startup = true)
    {
        clock = time ?? TimeProvider.System;
        connectedAt = clock.GetTimestamp();
        StartupPending = startup;
    }

    // Called by the session timer once the initial generation has been presented.
    // A slow or missing statistics reply must not keep the desktop at 720p.
    public VideoSettings? RestoreQuality(VideoSettings current, VideoSettings ceiling)
    {
        if (!StartupPending || clock.GetElapsedTime(connectedAt) < TimeSpan.FromSeconds(5)) return null;
        StartupPending = false;
        previous = null;
        var target = ceiling with
        {
            Generation = current.Generation,
            FramesPerSecond = Math.Min(current.FramesPerSecond, ceiling.FramesPerSecond)
        };
        return target == current ? null : target;
    }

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

    public static VideoSettings Initial(VideoSettings ceiling) => ceiling with
    {
        Bitrate = Math.Min(ceiling.Bitrate, 1_500_000),
        FramesPerSecond = Math.Min(ceiling.FramesPerSecond, 20),
        MaximumHeight = Math.Min(720, ceiling.MaximumHeight ?? 720)
    };

    public VideoSettings? Observe(ConnectionQualitySample sample, VideoSettings current, VideoSettings ceiling)
    {
        if (StartupPending) return null;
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
        // During steady state the requested quality is fixed. Use observed
        // frame delivery to reduce cadence without penalizing a static screen.
        int cadence = current.FramesPerSecond;
        bool pressure = queued || late || sample.ViewerDrops > prior.ViewerDrops + 2;
        if (pressure)
        {
            healthy = 0;
            if (sample.Seconds - lastChange < 3) return null;
            int sustainable = fps > 0 ? (int)(fps * 0.85) : cadence / 2;
            cadence = Math.Max(5, Math.Min(cadence * 3 / 4, sustainable));
        }
        else
        {
            if (fps < 4 || delivered <= 0 || sample.RttMilliseconds <= 0) { healthy = 0; return null; }
            if (++healthy < 2 || sample.Seconds - lastChange < 6) return null;
            cadence += Math.Max(2, cadence / 4);
        }
        var target = ceiling with
        {
            Generation = current.Generation,
            FramesPerSecond = Math.Min(cadence, ceiling.FramesPerSecond)
        };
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
