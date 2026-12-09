using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Devices;

internal sealed class ComputerThumbnails(string directory)
{
    private readonly object _sync = new();
    private int _generation;

    private string PathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".png");

    public ImageSource? Load(Guid id)
    {
        try
        {
            string path = PathFor(id);
            Guard(path);
            if (!File.Exists(path)) return null;
            using var input = File.OpenRead(path);
            if (input.Length > 512 * 1024) return null;
            var frame = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (frame.PixelWidth > 240 || frame.PixelHeight > 135) return null;
            frame.Freeze();
            return frame;
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error) || error is FormatException) { return null; }
    }

    public Task Save(Guid id, DecodedMedia frame)
    {
        int revision = Volatile.Read(ref _generation);
        // Copy the thumbnail before returning control to the renderer that owns the frame.
        int sourceWidth = frame.Frame.Width, sourceHeight = frame.Frame.Height;
        double scale = Math.Min(1, Math.Min(240d / sourceWidth, 135d / sourceHeight));
        int width = Math.Max(1, (int)(sourceWidth * scale)), height = Math.Max(1, (int)(sourceHeight * scale));
        byte[] bytes = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Buffer.BlockCopy(frame.Pixels, ((y * sourceHeight / height) * sourceWidth + x * sourceWidth / width) * 4,
                    bytes, (y * width + x) * 4, 4);

        return Task.Run(() =>
        {
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bytes, width * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            lock (_sync)
            {
                if (revision != _generation) return;
                string target = PathFor(id);
                Guard(target);
                Directory.CreateDirectory(directory);
                string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew)) encoder.Save(output);
                    File.Move(temporary, target, overwrite: true);
                }
                finally { File.Delete(temporary); }
            }
        });
    }

    public Task Delete(Guid? device = null) => Task.Run(() =>
    {
        lock (_sync)
        {
            Interlocked.Increment(ref _generation);
            Guard(directory);
            if (!Directory.Exists(directory)) return;
            string[] paths = device is { } id ? [PathFor(id)] : Directory.GetFiles(directory, "*.png");
            foreach (string path in paths)
            {
                Guard(path);
                File.Delete(path);
            }
        }
    });

    private static void Guard(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Thumbnail storage path is redirected");
            }
            catch (DirectoryNotFoundException) { }
            catch (FileNotFoundException) { }
        }
    }
}
