using System.Buffers.Binary;
using System.Text.Json;

namespace RelaxDesk.Tests.Transport;

internal static partial class VideoImpairmentReplay
{
    // Offline only. Reserve one full parity datagram per chosen prediction, paid
    // from synthetic payload. Never expose prediction parity to a legacy peer.
    private const int DataHeader = 20;
    private static int ProtectedPerSecond(int percent) => percent switch
    {
        0 => 0, 3 => 5, 6 => 10, _ => throw new ArgumentOutOfRangeException(nameof(percent))
    };

    private static int Payload(int index, int percent)
    {
        int ordinal = index - (index > 15 ? 2 : 1);
        int reserve = ProtectedPerSecond(percent) * Budget;
        return 5600 - (reserve / 28 + (ordinal < reserve % 28 ? 1 : 0));
    }

    private static bool Protect(int index, int percent)
    {
        int count = ProtectedPerSecond(percent);
        return index % 15 <= (index < 15 ? (count + 1) / 2 : count / 2) && index % 15 != 0;
    }

    private static byte[] EncodeParity(ReadOnlySpan<Packet> packets)
    {
        var parity = new byte[Budget - DataHeader];
        foreach (var packet in packets)
            XorPayload(parity, packet.Bytes);
        return parity;
    }

    private static void XorPayload(Span<byte> parity, byte[] datagram)
    {
        for (int i = DataHeader; i < datagram.Length; i++) parity[i - DataHeader] ^= datagram[i];
    }

    private static Packet? Recover(byte[] parity, IEnumerable<Packet> received, long at)
    {
        var survivors = received.Where(p => p.Arrival.HasValue).ToArray();
        if (survivors.Length == 0) return null;
        var template = survivors[0];
        int length = BinaryPrimitives.ReadInt32LittleEndian(template.Bytes.AsSpan(12));
        int width = Budget - DataHeader;
        int fragments = (length + width - 1) / width;
        if (fragments is < 2 or > 8 || survivors.Length != fragments - 1) return null;
        int missing = Enumerable.Range(0, fragments).Single(i => survivors.All(p => p.Index != i));
        foreach (var part in survivors) XorPayload(parity, part.Bytes);
        int size = Math.Min(width, length - missing * width);
        var bytes = new byte[size + DataHeader];
        template.Bytes.AsSpan(0, DataHeader).CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), missing);
        parity.AsSpan(0, size).CopyTo(bytes.AsSpan(DataHeader));
        return new(template.Sequence, missing, false, bytes, at, at);
    }

    internal static async Task<int> Protection(bool report)
    {
        int checks = 0;
        var parts = new Packet[5];
        for (int i = 0; i < parts.Length; i++)
        {
            var data = new byte[i == 4 ? 220 : Budget];
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), 4920);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), i);
            data.AsSpan(DataHeader).Fill((byte)(i + 1));
            parts[i] = new Packet(1, i, false, data, 0, 0);
        }
        foreach (var lost in parts)
        {
            var restored = Recover(EncodeParity(parts), parts.Except([lost]), 1);
            if (restored is null || !restored.Bytes.AsSpan().SequenceEqual(lost.Bytes))
                throw new IOException("XOR failed to restore exact datagram");
            checks++;
        }
        if (Recover(EncodeParity(parts), parts.Skip(2), 1) is not null)
            throw new IOException("XOR accepted two holes");
        checks++;
        foreach (var name in new[] { "clean", "random05", "random1", "random3" })
        foreach (int seed in report ? new[] { 71, 72, 73 } : new[] { 71 })
        foreach (int mbps in report ? new[] { 5, 20 } : new[] { 5 })
        {
            Result? baseline = null;
            foreach (int percent in new[] { 0, 3, 6 })
            {
                var result = await Measure(new(name, Mbps: mbps, Seed: seed, Seconds: report ? 90 : 5, Protection: percent));
                baseline ??= result;
                if (result.Bytes != baseline.Bytes || result.Lost != baseline.Lost ||
                    result.ParityBytes - baseline.ParityBytes > result.Bytes * percent / 100 ||
                    result.PredictedPayload + result.ParityBytes != baseline.PredictedPayload + baseline.ParityBytes ||
                    result.Admitted < baseline.Admitted || (name == "clean" && result.Missing != 0))
                    throw new IOException("Invalid matched protection budget or continuity regression");
                if (report) Console.WriteLine(JsonSerializer.Serialize(result));
                checks++;
            }
        }
        return checks;
    }
}
