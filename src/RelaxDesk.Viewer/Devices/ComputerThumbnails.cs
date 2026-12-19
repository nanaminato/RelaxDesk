using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Devices;

internal sealed class ComputerThumbnails(string directory)
{
    private readonly object _sync = new();
    private int _generation;

    private string PngPathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".png");
    private string JpgPathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".jpg");
    private string HashPathFor(Guid id) => Path.Combine(directory, id.ToString("N") + ".sha256");

    public ImageSource? Load(Guid id) =>
        TryLoadFile(JpgPathFor(id)) ?? TryLoadFile(PngPathFor(id));

    public string? ReadWallpaperHash(Guid id)
    {
        try
        {
            string jpg = JpgPathFor(id);
            string hashPath = HashPathFor(id);
            Guard(jpg);
            Guard(hashPath);
            if (!File.Exists(jpg) || !File.Exists(hashPath)) return null;
            string hash = File.ReadAllText(hashPath).Trim();
            return WallpaperThumbnailProtocol.IsValidSha256(hash) ? hash : null;
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error)) { return null; }
    }

    private static ImageSource? TryLoadFile(string path)
    {
        try
        {
            Guard(path);
            if (!File.Exists(path)) return null;
            using var input = File.OpenRead(path);
            if (input.Length > 512 * 1024) return null;
            var frame = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (frame.PixelWidth > WallpaperThumbnailProtocol.MaxWidth ||
                frame.PixelHeight > WallpaperThumbnailProtocol.MaxHeight) return null;
            frame.Freeze();
            return frame;
        }
        catch (Exception error) when (ComputerLibrary.StorageError(error) || error is FormatException or NotSupportedException) { return null; }
    }

    public Task SaveJpeg(Guid id, byte[] jpeg, string sha256)
    {
        if (jpeg.Length is < 4 or > WallpaperThumbnailProtocol.MaxBytes || !WallpaperThumbnailProtocol.IsValidSha256(sha256))
            return Task.CompletedTask;
        int revision = Volatile.Read(ref _generation);
        byte[] copy = jpeg.ToArray();
        return Task.Run(() =>
        {
            lock (_sync)
            {
                if (revision != _generation) return;
                string target = JpgPathFor(id);
                string hashTarget = HashPathFor(id);
                string stalePng = PngPathFor(id);
                Guard(target);
                Guard(hashTarget);
                Guard(stalePng);
                Directory.CreateDirectory(directory);
                string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllBytes(temp, copy);
                    File.Move(temp, target, overwrite: true);
                    File.WriteAllText(hashTarget, sha256);
                    if (File.Exists(stalePng)) File.Delete(stalePng);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        });
    }

    public Task Save(Guid id, DecodedMedia frame)
    {
        int revision = Volatile.Read(ref _generation);
        // Copy the thumbnail before returning control to the renderer that owns the frame.
        int sourceWidth = frame.Frame.Width, sourceHeight = frame.Frame.Height;
        double scale = Math.Min(1, Math.Min((double)WallpaperThumbnailProtocol.MaxWidth / sourceWidth,
            (double)WallpaperThumbnailProtocol.MaxHeight / sourceHeight));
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
                string target = PngPathFor(id);
                string staleJpg = JpgPathFor(id);
                string staleHash = HashPathFor(id);
                Guard(target);
                Guard(staleJpg);
                Guard(staleHash);
                Directory.CreateDirectory(directory);
                string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew)) encoder.Save(output);
                    File.Move(temporary, target, overwrite: true);
                    if (File.Exists(staleJpg)) File.Delete(staleJpg);
                    if (File.Exists(staleHash)) File.Delete(staleHash);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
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
            IEnumerable<string> paths = device is { } id
                ? [PngPathFor(id), JpgPathFor(id), HashPathFor(id)]
                : Directory.GetFiles(directory, "*.png")
                    .Concat(Directory.GetFiles(directory, "*.jpg"))
                    .Concat(Directory.GetFiles(directory, "*.sha256"));
            foreach (string path in paths)
            {
                if (!File.Exists(path)) continue;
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
