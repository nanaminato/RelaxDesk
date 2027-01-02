using Avalonia.Controls;
using Avalonia.VisualTree;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private async Task CheckReconnectCover(bool gpu)
    {
        var hwnd = _video.Surface.Handle;
        DesktopAttempt.Still Snapshot()
        {
            const int width = 640, height = 360;
            var source = new byte[width * height * 4];
            for (int i = 1; i < source.Length; i += 4) source[i] = 230;
            if (!gpu) return new(width, height, source);
            using var encoder = new H264Encoder(null, width, height, hardware: true, fps: 30, bitrate: 8_000_000);
            using var decoder = new H264Decoder(width, height, hardware: true);
            for (int i = 0; i < 15; i++)
            {
                if (encoder.EncodeBgra(source, i * 333333L, i == 0) is not { } packet) continue;
                using var surface = decoder.DecodeGpu(packet.Data, packet.Timestamp);
                if (surface is null) continue;
                using var renderer = new D3D11Renderer(surface, hwnd);
                if (!renderer.Present(surface, [], showPointer: false)) continue;
                var frame = DesktopAttempt.SnapshotGpu(renderer, surface, hwnd) ?? throw new IOException("GPU snapshot unavailable");
                int center = (frame.Height / 2 * frame.Width + frame.Width / 2) * 4;
                if (frame.Pixels[center + 1] < 190 || frame.Pixels[center] > 40 || frame.Pixels[center + 2] > 40)
                    throw new IOException("Unexpected GPU snapshot pixel");
                return frame;
            }
            throw new IOException("No hardware frame presented");
        }

        var size = Bounds;
        using var lifetime = new CancellationTokenSource();
        _lifetime = lifetime;
        try
        {
            BeginReconnect(false, await Task.Run(Snapshot));
            await Task.Delay(160);
            var still = _still;
            BeginReconnect(false, null);
            if (still is null || _still != still || !_reconnect.IsOpen || _reconnect.Child is not { } panel ||
                TopLevel.GetTopLevel(panel) == this || _chrome.IsEnabled || WindowState != WindowState.FullScreen ||
                Bounds != size || Math.Abs(panel.Bounds.Width - _canvas.Bounds.Width) > 1)
                throw new IOException("Reconnect did not preserve fullscreen cover and snapshot");
            if (gpu) _ = await Task.Run(Snapshot);
            panel.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new(Button.ClickEvent));
            if (!lifetime.IsCancellationRequested) throw new IOException("Reconnect cancellation failed");
        }
        finally
        {
            _lifetime = null;
            EndReconnect();
        }
        if (_still is not null || _reconnect.Child is not null || _reconnect.IsOpen || !_chrome.IsEnabled)
            throw new IOException("Reconnect cover leaked");
        Console.WriteLine($"PASS fullscreen reconnect, retained snapshot, cancellation and teardown gpu={gpu}");
    }
}
