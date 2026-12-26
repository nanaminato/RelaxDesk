namespace RelaxDesk.Core.Media;

/// <summary>Validate actual Annex B parameter sets before publishing a Main10 PQ keyframe.
/// The v1 profile deliberately rejects ambiguous colour signalling and unsupported SPS tools.</summary>
public static class HevcHdrFormat
{
    public static bool IsMain10Pq(ReadOnlySpan<byte> accessUnit) =>
        Inspect(accessUnit, false, out _, out _, out _);

    // Encoder only. Some MFTs omit colour_description even for tagged P010 input.
    // Only fill an absent triplet in an explicitly limited-range VUI. Never relabel
    // conflicting colour, SDR capture, 8-bit HEVC or received frames.
    public static bool TryPreparePqKeyFrame(byte[] encoded, out byte[] result)
    {
        result = encoded;
        if (!Inspect(encoded, true, out int start, out int length, out byte[]? replacement)) return false;
        if (replacement is null) return true;
        int size = encoded.Length - length + replacement.Length;
        if (size > MediaProtocol.PayloadLimit) return false;
        result = new byte[size];
        encoded.AsSpan(0, start).CopyTo(result);
        replacement.CopyTo(result, start);
        encoded.AsSpan(start + length).CopyTo(result.AsSpan(start + replacement.Length));
        return IsMain10Pq(result);
    }

    private static bool Inspect(ReadOnlySpan<byte> accessUnit, bool fillMissing,
        out int offset, out int length, out byte[]? replacement)
    {
        offset = length = 0;
        replacement = null;
        int total = accessUnit.Length;
        ReadOnlySpan<byte> prefix = [0, 0, 1];
        bool found = false;
        int start = accessUnit.IndexOf(prefix);
        while (start >= 0)
        {
            accessUnit = accessUnit[(start + 3)..];
            if (accessUnit.Length < 3) return false;
            int type = (accessUnit[0] >> 1) & 63;
            if (type < 32) return found && type is >= 16 and <= 21;
            start = accessUnit.IndexOf(prefix);
            if (type != 33) continue;
            if (start is < 3 or > 4096 || found || (accessUnit[0] & 0x81) != 0 || accessUnit[1] != 1) return false;
            offset = total - accessUnit.Length + 2;
            length = start - 2;
            while (length > 0 && accessUnit[length + 1] == 0) length--;
            if (!CheckSps(accessUnit.Slice(2, length), fillMissing, out replacement)) return false;
            found = true;
        }
        return false;
    }

    private static bool CheckSps(ReadOnlySpan<byte> escaped, bool fillMissing, out byte[]? replacement)
    {
        replacement = null;
        Span<byte> rbsp = stackalloc byte[4096];
        int size = 0, zeros = 0;
        foreach (byte b in escaped)
        {
            if (zeros == 2 && b == 3) { zeros = 0; continue; }
            rbsp[size++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        var bits = new Bits(rbsp[..size]);
        bits.Skip(4);
        int layers = bits.Read(3);
        bits.Skip(1);
        if (layers > 6 || bits.Read(2) != 0) return false;
        bits.Skip(1);
        if (bits.Read(5) != 2) return false; // general_profile_idc Main 10
        bits.Skip(88);
        int skip = 0;
        for (int i = 0; i < layers; i++) skip += bits.Read(1) * 88 + bits.Read(1) * 8;
        bits.Skip(skip + (layers == 0 ? 0 : (8 - layers) * 2));
        bits.Ue();
        if (bits.Ue() != 1) return false; // chroma_format_idc 4:2:0
        bits.Ue(); bits.Ue();
        if (bits.Read(1) != 0) bits.SkipUe(4);
        if (bits.Ue() != 2 || bits.Ue() != 2) return false;
        int pocBits = bits.Ue() + 4;
        if (pocBits > 16) return false;
        bits.SkipUe(3 * (bits.Read(1) != 0 ? layers + 1 : 1));
        bits.SkipUe(6);
        if (bits.Read(1) != 0 && bits.Read(1) != 0) return false; // custom scaling lists
        bits.Skip(2);
        if (bits.Read(1) != 0) { bits.Skip(8); bits.SkipUe(2); bits.Skip(1); }
        int sets = bits.Ue();
        if (sets > 64) return false;
        int deltas = 0;
        for (int i = 0; i < sets; i++)
        {
            if (i != 0 && bits.Read(1) != 0)
            {
                bits.Skip(1); bits.Ue();
                int count = 0;
                for (int j = 0; j <= deltas; j++)
                    if (bits.Read(1) != 0 || bits.Read(1) != 0) count++;
                deltas = count;
            }
            else
            {
                deltas = bits.Ue() + bits.Ue();
                if (deltas > 32) return false;
                for (int j = 0; j < deltas; j++) { bits.Ue(); bits.Skip(1); }
            }
        }
        if (bits.Read(1) != 0)
        {
            int count = bits.Ue();
            if (count > 32) return false;
            bits.Skip(count * (pocBits + 1));
        }
        bits.Skip(2);
        if (bits.Read(1) == 0) return false; // VUI
        if (bits.Read(1) != 0 && bits.Read(8) == 255) bits.Skip(32);
        if (bits.Read(1) != 0) bits.Skip(1);
        if (bits.Read(1) == 0) return false; // video_signal_type_present_flag
        bits.Skip(3);
        if (bits.Read(1) != 0) return false;
        if (bits.Read(1) == 1)
            return bits.Read(8) == 9 && bits.Read(8) == 16 && bits.Read(8) == 9 && bits.Valid;
        if (!fillMissing || !bits.Valid || size * 8 - bits.Position < 9) return false;

        // Insert exactly 24 bits so timing, extensions and rbsp_trailing_bits keep
        // their original alignment. Re-escape after insertion, including boundaries.
        int flag = bits.Position - 1;
        Span<byte> updated = stackalloc byte[size + 3];
        updated.Clear();
        for (int i = 0; i < updated.Length * 8; ++i)
        {
            int source = i > flag + 24 ? i - 24 : i;
            int bit = i == flag ? 1 : i > flag && i <= flag + 24
                ? (0x091009 >> (flag + 24 - i)) & 1
                : (rbsp[source >> 3] >> (7 - (source & 7))) & 1;
            updated[i >> 3] |= (byte)(bit << (7 - (i & 7)));
        }
        var output = new List<byte>(updated.Length + 8);
        zeros = 0;
        foreach (byte b in updated)
        {
            if (zeros == 2 && b <= 3) { output.Add(3); zeros = 0; }
            output.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        replacement = output.ToArray();
        return true;
    }

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;
        public int Position => _offset;
        public bool Valid => _offset <= _data.Length * 8;
        public void Skip(int count) => _offset += count;
        public int Read(int count)
        {
            int value = 0;
            while (count-- > 0)
            {
                int index = _offset++;
                if (!Valid) return 0;
                value = (value << 1) | ((_data[index >> 3] >> (7 - (index & 7))) & 1);
            }
            return value;
        }
        public int Ue()
        {
            int zeros = 0;
            while (Read(1) == 0)
                if (++zeros > 20 || !Valid) { _offset = _data.Length * 8 + 1; return 0; }
            return (1 << zeros) - 1 + Read(zeros);
        }
        public void SkipUe(int count) { while (count-- > 0) Ue(); }
    }
}
