using RelaxDesk.Core.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private readonly CheckBox _wallpapers = new() { Content = Strings.Get("Desktop.Wallpapers") };
    private readonly List<(Image Target, Bitmap Pixels)> _images = [];
    private int _wallpaperRevision;

    private void ClearWallpapers()
    {
        ++_wallpaperRevision;
        foreach (var (target, pixels) in _images)
        {
            target.Source = null;
            pixels.Dispose();
        }
        _images.Clear();
    }

    private void AddWallpaper(Button select, Guid id, string label)
    {
        int revision = _wallpaperRevision;
        var image = new Image { Width = 58, Height = 34, Stretch = Stretch.UniformToFill };
        select.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children =
            {
                image, new TextBlock { Text = label, MaxWidth = 134, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };
        ToolTip.SetTip(select, label);
        bool loaded = false;
        image.EffectiveViewportChanged += async (_, args) =>
        {
            if (loaded || revision != _wallpaperRevision ||
                !args.EffectiveViewport.Intersects(new Rect(0, 0, 58, 34))) return;
            loaded = true;
            try
            {
                var bitmap = await Task.Run(() =>
                {
                    if (_library.ReadWallpaper(id) is not { } bytes) return null;
                    using var data = new MemoryStream(bytes, writable: false);
                    return Bitmap.DecodeToWidth(data, 116);
                });
                if (bitmap is null) return;
                if (revision != _wallpaperRevision) { bitmap.Dispose(); return; }
                image.Source = bitmap;
                _images.Add((image, bitmap));
            }
            catch (Exception error) when (CredentialError(error) || error is ArgumentException or NotSupportedException)
            {
                // A missing or corrupt optional thumbnail never prevents opening the host.
            }
        };
    }

    private async Task StoreWallpaper(Guid id, string pin, byte[] bytes, string digest)
    {
        try { await Task.Run(() => _library.SaveWallpaper(id, pin, bytes, digest)); }
        catch (Exception error) when (CredentialError(error) || error is ArgumentException or NotSupportedException)
        {
            _status.Text = Strings.Get("Desktop.WallpaperError");
        }
    }
}
