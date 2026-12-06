using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal static class PhysicalChromaVerification
{
    public static void Run(Application app)
    {
        var image = new Image();
        var window = new Window { Title = "RelaxDesk 4:4:4 display verification", Width = 800, Height = 500,
            Content = image, ShowActivated = false };
        var renderer = new CpuBitmapRenderer(image);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        bool finished = false;
        window.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            deadline.Cancel();
        };
        window.Loaded += async (_, _) =>
        {
            try { await Task.Run(Verify); }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { renderer.Clear(); finished = true; window.Close(); app.Shutdown(Environment.ExitCode); }
        };
        app.Run(window);

        void Verify()
        {
            // The capture is thread-owned. Keep all capture operations on this worker.
            var token = deadline.Token;
            var codec = H264444Codec.Probe(true, token) ?? throw new IOException("FFmpeg 4:4:4 is unavailable");
            using var capture = new DxgiCaptureBackend();
            using var encoder = codec.CreateEncoder();
            using var decoder = new MediaDecoder(() => throw new IOException("Unexpected keyframe request"),
                highChroma: codec, cancellation: token);
            var metrics = new PipelineMetrics();
            byte[]? readback = null;
            const int frames = 30;
            for (int index = 0; index < frames + 5; index++)
            {
                token.ThrowIfCancellationRequested();
                if (index == 5) metrics = new();
                var captured = capture.Capture(50) ?? capture.CachedFrame() ?? throw new IOException("No captured desktop frame");
                var pixels = CaptureFrameRefresh.ReadPixels(capture, captured, ref readback);
                var payload = encoder.Encode(pixels, captured.Width, captured.Height, token);
                var frame = new MediaFrame(MediaCodec.H264444, index + 1, index * 333_333L,
                    captured.Width, captured.Height, true, false, 0, 0, CaptureMetadataCodec.Encode(captured.Metadata), payload);
                var decoded = decoder.DecodePooled(frame) ?? throw new IOException("4:4:4 returned no decoded image");
                try
                {
                    double submitMs = window.Dispatcher.Invoke(() =>
                    {
                        double elapsed = renderer.Submit(decoded);
                        if (image.Source is not BitmapSource bitmap || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
                            throw new IOException("WPF bitmap dimensions differ from the captured frame");
                        return elapsed;
                    }, DispatcherPriority.Render, token);
                    if (index >= 5)
                    {
                        metrics.Add("decode", decoded.DecodeMilliseconds);
                        metrics.Add("bitmap_submit", submitMs);
                        metrics.Frame(payload.Length);
                    }
                }
                finally
                {
                    if (!renderer.IsRetaining(decoded)) decoded.Dispose();
                }
            }
            var result = metrics.Snapshot(0, 0);
            Console.WriteLine(FormattableString.Invariant(
                $"PASS physical 4:4:4 WPF bitmap frames={result.Frames} fps={result.Frames / result.ElapsedSeconds:F2} capture_color={capture.ColorStatus}"));
            foreach (var stage in result.Stages)
                Console.WriteLine(FormattableString.Invariant($"{stage.Name} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
        }
    }
}
