namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    // Only inspect the synthetic Annex B prefix, stopping at the first slice.
    // A recovery point is a diagnostic, never a substitute for SPS/PPS/IDR.
    private static void TraceAvcRefresh(long sequence, ReadOnlySpan<byte> data, bool key, bool forced,
        bool requested, long instance)
    {
        bool sps = false, pps = false, idr = false;
        int recovery = -1;
        while (!data.IsEmpty)
        {
            int start = data.IndexOf("\0\0\x01"u8);
            if (start < 0 || start + 3 >= data.Length) break;
            data = data[(start + 3)..];
            int type = data[0] & 31;
            if (type is 1 or 5) { idr = type == 5; break; }
            if (type == 7) sps = true;
            if (type == 8) pps = true;
            if (type == 6 && recovery < 0) recovery = RecoveryPointPrefix(data[1..]);
            data = data[1..];
        }
        if (key || forced || idr || recovery >= 0)
            Console.WriteLine($"lab_blur avc {sequence} bootstrap={(sps && pps && idr ? 1 : 0)} recovery={recovery} " +
                $"request={(requested ? 1 : 0)} instance={instance}");
    }

    // The same SEI NAL can contain buffering period, picture timing and
    // recovery point payloads. Sizes are specified before emulation prevention.
    private static int RecoveryPointPrefix(ReadOnlySpan<byte> data)
    {
        Span<byte> rbsp = stackalloc byte[256];
        int count = 0, zeros = 0;
        foreach (byte b in data)
        {
            if (zeros >= 2 && b == 1) break;
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            zeros = b == 0 ? zeros + 1 : 0;
            rbsp[count++] = b;
            if (count == rbsp.Length) break;
        }
        for (int offset = 0; offset + 2 <= count;)
        {
            int type = 0;
            while (offset < count && rbsp[offset] == 255) { type += 255; offset++; }
            if (offset + 2 > count) break;
            type += rbsp[offset++];
            int size = rbsp[offset++];
            if (size == 255 || offset + size > count) break;
            if (type == 6 && size >= 2) return (rbsp[offset] << 8) | rbsp[offset + 1];
            offset += size;
        }
        return -1;
    }
}
