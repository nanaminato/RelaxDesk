using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    internal static void VerifyReconnectGpu(Application app)
    {
        var window = new ViewerWindow { ShowActivated = false };
        window.Loaded += async (_, _) =>
        {
            using var child = new NativeVideoHost();
            try
            {
                window.ShowConnectedView(true);
                window.videoPanel.Children.Add(child);
                window.UpdateLayout();
                await System.Windows.Threading.Dispatcher.Yield();
                var hwnd = child.Handle;
                BitmapSource RenderAndSnapshot()
                {
                    const int w = 640, h = 360;
                    var pixels = new byte[w * h * 4];
                    for (int i = 0; i < pixels.Length; i += 4) pixels[i + 1] = 230;
                    using var encoder = new H264Encoder(null, w, h, hardware: true, fps: 30, bitrate: 8_000_000);
                    using var decoder = new H264Decoder(w, h, hardware: true);
                    for (int i = 0; i < 15; i++)
                    {
                        if (encoder.EncodeBgra(pixels, i * 333333L, i == 0) is not { } packet) continue;
                        using var surface = decoder.DecodeGpu(packet.Data, packet.Timestamp);
                        if (surface is null) continue;
                        using var renderer = new D3D11Renderer(surface, hwnd);
                        if (!renderer.Present(surface, [], showPointer: false)) continue;
                        return SnapshotVideo(renderer, surface, hwnd) ??
                            throw new IOException($"Could not redraw the presented frame: {renderer.Diagnostics()}");
                    }
                    throw new IOException("No decoded test surface was presented");
                }
                var snapshot = await Task.Run(RenderAndSnapshot);
                if (snapshot is not { IsFrozen: true }) throw new IOException("Missing D3D reconnect bitmap");
                var pixel = new byte[4];
                snapshot.CopyPixels(new Int32Rect(snapshot.PixelWidth / 2, snapshot.PixelHeight / 2, 1, 1), pixel, 4, 0);
                if (pixel[1] < 190 || pixel[0] > 40 || pixel[2] > 40) throw new IOException("Unexpected GPU snapshot pixel");
                window.BeginReconnectView(snapshot);
                await System.Windows.Threading.Dispatcher.Yield();
                if (window._reconnectCover is not { HasFrame: true, IsVisible: true })
                    throw new IOException("Missing cover over native video child");
                // The replacement swap chain must be able to present before the cover closes.
                _ = await Task.Run(RenderAndSnapshot);
                window.FinishReconnectView(true);
                Console.WriteLine($"PASS WPF GPU reconnect snapshot {snapshot.PixelWidth}x{snapshot.PixelHeight}, hardware H.264 and D3D11");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            finally
            {
                window.FinishReconnectView(false);
                window.videoPanel.Children.Remove(child);
                window.Close();
            }
        };
        app.Run(window);
    }

    internal static void VerifyReconnectView(Application app)
    {
        var window = new ViewerWindow { ShowActivated = false };
        window.Loaded += async (_, _) =>
        {
            int count = 0;
            void Check(bool value, string detail)
            {
                if (!value) throw new IOException(detail);
                count++;
            }
            try
            {
                using var session = new CancellationTokenSource();
                window._session = session;
                window.ShowConnectedView(true);
                window.UpdateLayout();
                var original = window.RestoreBounds;
                var toolbar = window._sessionToolbar;
                var frame = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgr32, null, new byte[16], 8);
                window.BeginReconnectView(frame);
                await System.Windows.Threading.Dispatcher.Yield();
                var cover = window._reconnectCover!;
                Check(cover is { IsVisible: true, HasFrame: true } && cover.Owner == window, "frozen view missing");
                Check(window._desktopView && window.RestoreBounds == original, "window bounds changed");
                Check(toolbar is { IsEnabled: false }, "toolbar still accepts commands");
                window.BeginReconnectView(null);
                Check(window._reconnectCover == cover && cover.HasFrame, "retry replaced cover");
                window.ShowConnectedView(true);
                window._inputAuthorized = true;
                window._viewportInputReady = true;
                int before = window._outgoing.Depth;
                window.Send(65, false);
                Check(!window._viewportInputReady && window._outgoing.Depth == before, "input before presentation");
                window.FinishReconnectView(true);
                Check(!cover.HasFrame && !cover.IsVisible && window._reconnectCover is null, "snapshot retained");
                Check(window._sessionToolbar == toolbar && toolbar!.IsEnabled && window._viewportInputReady, "input not restored");
                window.ToggleFullScreen();
                window.BeginReconnectView(null);
                await System.Windows.Threading.Dispatcher.Yield();
                Check(window._fullScreen && window._reconnectCover is { HasFrame: false, IsVisible: true }, "full screen lost");
                window.FinishReconnectView(true);
                Check(window._fullScreen && window._sessionToolbar == toolbar, "full screen not retained");
                window.ToggleFullScreen();
                window._session = null;

                int attempts = 0;
                var target = new ConnectionTarget("localhost", 48200, true, new string('A', 64), "", SessionCapabilities.All);
                await window.RunConnection(target, (attempt, pin, ct, connected) =>
                {
                    attempts++;
                    window.BeginReconnectView(frame);
                    window.Dispatcher.BeginInvoke(() =>
                    {
                        window._reconnectCover!.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    });
                    return Task.FromResult(new AttemptResult(new VideoStallException(), true, target.Pin,
                        SessionCapabilities.All, false, false, false));
                });
                Check(attempts == 1 && window._connectionPhase == ConnectionPhase.Disconnected, "cancel retried");
                Check(window._reconnectCover is null && !window._desktopView && window._sessionToolbar is null,
                    "cancel left stale desktop");
                Console.WriteLine($"PASS {count} WPF reconnect checks: bounds, frozen image, input gate, toolbar, fullscreen and cancellation");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
            }
            finally
            {
                window._session = null;
                window.StopConnection();
                window.FinishReconnectView(false);
                window.Close();
            }
        };
        app.Run(window);
    }
}
