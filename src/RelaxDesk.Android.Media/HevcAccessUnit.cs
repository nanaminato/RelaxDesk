namespace RelaxDesk.Mobile.Media;

public static class HevcAccessUnit
{
    const int MaxParameterSetBytes = 64 * 1024;

    public static bool HasBootstrap(ReadOnlySpan<byte> data) => TryBootstrap(data, out _, out _, out _);

    public static bool TryGetCodecSpecificData(ReadOnlySpan<byte> data, out byte[] csd)
    {
        csd = [];
        if (!TryBootstrap(data, out var vps, out var sps, out var pps)) return false;
        csd = new byte[12 + data[vps].Length + data[sps].Length + data[pps].Length];
        int offset = 0;
        Append(data[vps], csd, ref offset);
        Append(data[sps], csd, ref offset);
        Append(data[pps], csd, ref offset);
        return true;
    }

    static void Append(ReadOnlySpan<byte> nal, Span<byte> buffer, ref int offset)
    {
        buffer[offset + 3] = 1;
        nal.CopyTo(buffer[(offset + 4)..]);
        offset += 4 + nal.Length;
    }

    static bool TryBootstrap(ReadOnlySpan<byte> data, out Range vps, out Range sps, out Range pps)
    {
        vps = sps = pps = default;
        int start = AvcAccessUnit.FindStart(data, 0, out int nal);
        if (start < 0 || data[..start].ContainsAnyExcept((byte)0)) return false;
        int parameterSets = 0;
        while (start >= 0)
        {
            int next = AvcAccessUnit.FindStart(data, nal, out int nextNal);
            int end = next < 0 ? data.Length : next;
            while (end > nal && data[end - 1] == 0) end--;
            if (end - nal < 3 || (data[nal] & 0x80) != 0 || (data[nal + 1] & 7) == 0) return false;

            int type = (data[nal] >> 1) & 63;
            if (type < 32) return type is >= 16 and <= 21 && parameterSets == 7;
            if (type is >= 32 and <= 34)
            {
                if (end - nal > MaxParameterSetBytes) return false;
                parameterSets |= 1 << (type - 32);
                if (type == 32) vps = nal..end;
                if (type == 33) sps = nal..end;
                if (type == 34) pps = nal..end;
            }
            start = next;
            nal = nextNal;
        }
        return false;
    }
}
