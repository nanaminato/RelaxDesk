namespace RelaxDesk.Windows.Verification;

// Test source and tablet oracle. No desktop pixels. The top row is a source
// step and its inverse. The samples below it are fixed and scrolling digits.
public sealed class PeriodicBlurChart
{
    public const int Width = 1920, Height = 1080, CropWidth = 320, CropHeight = 144;
    private const int Period = 2048, FixedRows = 80;
    private static readonly int[] Glyphs =
    [
        0x699996, 0x262227, 0x69124F, 0xE1611E, 0x99F111,
        0xF8E11E, 0x68E996, 0xF12244, 0x696996, 0x699716
    ];
    private readonly byte[] _sheet;
    private readonly byte[] _frame;
    private readonly int _stride;

    public PeriodicBlurChart(bool crop)
    {
        int width = crop ? CropWidth : Width;
        _stride = width * 4;
        _sheet = new byte[Period * _stride];
        _frame = new byte[(crop ? CropHeight : Height) * _stride];
        for (int y = 0; y < Period; ++y)
        for (int x = 0; x < width; ++x)
        {
            int row = y / 16;
            int scale = row % 2 + 1;
            int column = x / (5 * scale);
            uint seed = unchecked((uint)(column * 747796405 + row * 2891336453L));
            seed = (seed ^ (seed >> 16)) * 2246822519u;
            int sx = x / scale % 5, sy = y % 16 / scale;
            int glyph = Glyphs[(seed >> 12) % 10];
            bool Ink(int dx) => dx >= 0 && dx < 4 && sy < 6 && column % 12 < 10 &&
                (glyph & (1 << (23 - sy * 4 - dx))) != 0;
            // Fractional horizontal origin per glyph, like antialiased small text.
            int fraction = (int)(seed & 63);
            int coverage = (Ink(sx) ? 256 - fraction : 0) + (Ink(sx - 1) ? fraction : 0);
            byte value = (byte)(240 - (184 + (int)((seed >> 8) & 31)) * coverage / 256);
            int offset = y * _stride + x * 4;
            _sheet[offset] = _sheet[offset + 1] = _sheet[offset + 2] = value;
            _sheet[offset + 3] = 255;
        }
        _sheet.AsSpan(0, FixedRows * _stride).CopyTo(_frame);
    }

    // Only the test encoder consumes this buffer, synchronously.
    public byte[] Frame(int step)
    {
        int start = (step * 3 % Period) * _stride;
        var target = _frame.AsSpan(FixedRows * _stride);
        int first = Math.Min(target.Length, _sheet.Length - start);
        _sheet.AsSpan(start, first).CopyTo(target);
        _sheet.AsSpan(0, target.Length - first).CopyTo(target[first..]);
        for (int x = 0; x < CropWidth; ++x)
        {
            bool white = (((step >> (x / 10 % 16)) & 1) != 0) ^ (x >= 160);
            _frame.AsSpan(x * 4, 3).Fill(white ? (byte)240 : (byte)16);
        }
        for (int y = 1; y < 16; ++y) _frame.AsSpan(0, CropWidth * 4).CopyTo(_frame.AsSpan(y * _stride));
        return _frame;
    }

    // Green equals luma on this monochrome source. Edge loss is the drop in
    // mean horizontal contrast over known glyph boundaries, in sample levels.
    public int Measure(int[] pixels, out int fixedLoss, out int motionLoss, out int fixedError, out int motionError)
    {
        fixedLoss = motionLoss = fixedError = motionError = 0;
        int step = 0;
        for (int bit = 0; bit < 16; ++bit)
        {
            int i = CropWidth * 8 + bit * 10 + 5;
            int delta = ((pixels[i] >> 8) & 255) - ((pixels[i + 160] >> 8) & 255);
            if (Math.Abs(delta) < 100) return -1;
            if (delta > 0) step |= 1 << bit;
        }
        var reference = Frame(step);
        (fixedLoss, fixedError) = Region(16, FixedRows);
        (motionLoss, motionError) = Region(FixedRows, CropHeight);
        return step;

        (int Loss, int Error) Region(int start, int end)
        {
            int edges = 0, loss = 0, error = 0;
            for (int y = start; y < end; ++y)
            for (int i = y * CropWidth + 1; i < (y + 1) * CropWidth; ++i)
            {
                int actual = (pixels[i] >> 8) & 255;
                int expected = reference[i * 4];
                error += Math.Abs(expected - actual);
                int contrast = Math.Abs(expected - reference[i * 4 - 4]);
                if (contrast < 100) continue;
                ++edges;
                loss += contrast - Math.Abs(actual - ((pixels[i - 1] >> 8) & 255));
            }
            return (loss * 100 / edges, error * 100 / ((CropWidth - 1) * (end - start)));
        }
    }
}
