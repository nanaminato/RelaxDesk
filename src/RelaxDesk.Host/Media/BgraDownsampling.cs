namespace RelaxDesk.Host;

internal static class BgraDownsampling
{
    public static byte[] Resize(byte[] source, int width, int height, int outputWidth, int outputHeight)
    {
        if (outputWidth < 2 || outputHeight < 2 || outputWidth > width || outputHeight > height ||
            source.Length != checked(width * height * 4))
            throw new InvalidDataException("Invalid BGRA downsampling dimensions");
        var output = new byte[checked(outputWidth * outputHeight * 4)];
        int destination = 0;
        for (int y = 0; y < outputHeight; y++)
        {
            int top = y * height / outputHeight;
            int bottom = (y + 1) * height / outputHeight;
            for (int x = 0; x < outputWidth; x++)
            {
                int left = x * width / outputWidth;
                int right = (x + 1) * width / outputWidth;
                int blue = 0, green = 0, red = 0;
                for (int row = top; row < bottom; row++)
                {
                    int pixel = (row * width + left) * 4;
                    for (int column = left; column < right; column++, pixel += 4)
                    {
                        blue += source[pixel];
                        green += source[pixel + 1];
                        red += source[pixel + 2];
                    }
                }
                int count = (right - left) * (bottom - top);
                output[destination++] = (byte)(blue / count);
                output[destination++] = (byte)(green / count);
                output[destination++] = (byte)(red / count);
                output[destination++] = 255;
            }
        }
        return output;
    }
}
