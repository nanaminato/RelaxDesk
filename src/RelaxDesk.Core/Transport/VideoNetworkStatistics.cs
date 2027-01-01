namespace RelaxDesk.Core.Transport;

public readonly record struct QuicPathStatistics(uint RttMicroseconds, uint RttVariationMicroseconds,
    ulong ReceivedPackets, ulong ReorderedPackets, ulong ReceiverQueueDrops, QuicSendStatistics? Send = null);

public sealed record QuicSendStatistics(ulong SentPackets, ulong EstimatedLostPackets,
    int? VideoQueueDepth = null, long? VideoQueueDrops = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    uint? RttMicroseconds = null)
{
    public const int HostVideoQueueCapacity = 2;

    public double? EstimatedLossPercent() =>
        SentPackets > 0 && IsValid ? EstimatedLostPackets * 100d / SentPackets : null;

    public static QuicSendStatistics FromCounters(ulong sent, ulong suspected, ulong spurious) =>
        new(sent, Math.Min(sent, suspected > spurious ? suspected - spurious : 0));

    public bool IsValid => EstimatedLostPackets <= SentPackets && RttMicroseconds is not 0 &&
        (VideoQueueDepth is null && VideoQueueDrops is null || VideoQueueDepth is >= 0 and <= HostVideoQueueCapacity && VideoQueueDrops is >= 0);
}

public interface IQuicPathStatistics
{
    QuicPathStatistics? ReadPathStatistics();
}

public sealed record VideoQueueStatistics(int Depth, long Dropped, long BackpressureMilliseconds)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? Clock100Ns { get; init; }

    public bool IsValid => Clock100Ns is null or > 0 && Depth is >= 0 and <= QuicSendStatistics.HostVideoQueueCapacity &&
        Dropped >= 0 && BackpressureMilliseconds >= 0;
}

public readonly record struct DatagramVideoStatistics(long DeliveredFrames, long MissingFrames, int ReassemblyDepth,
    double? FrameArrivalJitterMs = null, long DiscardedAssemblies = 0);

public readonly record struct VideoNetworkStatistics(QuicPathStatistics? Quic, DatagramVideoStatistics Frames, QuicSendStatistics? HostSend = null);
