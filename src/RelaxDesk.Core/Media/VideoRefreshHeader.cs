namespace RelaxDesk.Core.Media;

// Recovery point SEI alone does not bootstrap a new decoder.
internal readonly record struct VideoRefreshHeader(bool Idr, bool Independent, int RecoveryPrefix)
{
    public static VideoRefreshHeader Inspect(ReadOnlySpan<byte> data, bool hevc = false)
    {
        bool vps = !hevc, sps = false, pps = false, idr = false;
        int recovery = -1;
        while (!data.IsEmpty)
        {
            int start = data.IndexOf("\0\0\x01"u8);
            if (start < 0 || start + 3 >= data.Length) break;
            data = data[(start + 3)..];
            if (hevc)
            {
                if (data.Length < 2) break;
                int unit = (data[0] >> 1) & 63;
                if (unit < 32) { idr = unit is 19 or 20; break; }
                vps |= unit == 32;
                sps |= unit == 33;
                pps |= unit == 34;
                if (unit == 39 && recovery < 0) recovery = RecoveryPointPrefix(data[2..]);
                data = data[2..];
                continue;
            }
            int type = data[0] & 31;
            if (type is 1 or 5) { idr = type == 5; break; }
            if (type == 7) sps = true;
            if (type == 8) pps = true;
            if (type == 6 && recovery < 0) recovery = RecoveryPointPrefix(data[1..]);
            data = data[1..];
        }
        return new(idr, vps && sps && pps && idr, recovery);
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
