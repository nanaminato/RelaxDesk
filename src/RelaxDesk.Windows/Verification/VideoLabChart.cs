namespace RelaxDesk.Windows.Verification;

// Synthetic QA source. The top strip identifies the integer scroll
// position so that PixelCopy need not guess which decoded frame is on Surface.
public static class VideoLabChart
{
    public const int Width = 1640, Height = 640;
    private const int Rows = 128;
    private static readonly int[] Digits =
    [
        0b111_101_101_101_111, 0b010_110_010_010_111, 0b111_001_111_100_111,
        0b111_001_111_001_111, 0b101_101_111_001_001, 0b111_100_111_001_111,
        0b111_100_111_101_111, 0b111_001_010_010_010, 0b111_101_111_101_111,
        0b111_101_111_001_111
    ];

    public static void Paint(byte[] bgra, int phase)
    {
        if (bgra.Length != Width * Height * 4) throw new ArgumentException("Unexpected chart size");
        for (int y = 0; y < Rows; y++)
        for (int x = 0; x < Width; x++)
        {
            int offset = 4 * (y * Width + x);
            int px = x + 2 * phase, py = y - 16;
            bool ink = py >= 0 && px % 10 < 6 && py % 16 < 10 &&
                (Digits[(px / 10 + py / 16 * 3) % 10] & (1 << (14 - py % 16 / 2 * 3 - px % 10 / 2))) != 0;
            int value = y < 16 ? (((phase | 0x50) >> (x / 16 % 8)) & 1) * 255 : ink ? 24 : 240;
            bgra[offset] = (byte)(ink && py / 16 % 3 == 1 ? 216 : value);
            bgra[offset + 1] = (byte)value;
            bgra[offset + 2] = (byte)(ink && py / 16 % 3 == 2 ? 216 : value);
        }
    }

    public static (double Luma, double Color) Measure(byte[] bgra)
    {
        int marker = 0;
        for (int bit = 0; bit < 8; bit++)
            if (bgra[4 * (Width * 8 + 8 + 16 * bit) + 1] >= 128) marker |= 1 << bit;
        if ((marker & 0xf0) != 0x50) throw new IOException("Unreadable chart marker");
        byte[] source = new byte[bgra.Length];
        Paint(source, marker & 15);
        long y = 0, rgb = 0, colored = 0;
        for (int i = 16 * Width * 4; i < Rows * Width * 4; i += 4)
        {
            int b = bgra[i] - source[i], g = bgra[i+1] - source[i+1], r = bgra[i+2] - source[i+2];
            y += Math.Abs(29 * b + 150 * g + 77 * r);
            if (source[i] == source[i+2]) continue;
            rgb += Math.Abs(b) + Math.Abs(g) + Math.Abs(r);
            colored++;
        }
        return (y / (256d * Width * (Rows - 16)), rgb / (3d * colored));
    }
}
