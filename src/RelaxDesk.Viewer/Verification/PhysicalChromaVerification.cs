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
    public static void Run(Application app, bool restartDecoder = false)
    {
        var image = new Image();
        var window = new Window { Title = "RelaxDesk 4:4:4 display verification", Width = 800, Height = 500,
            Content = image, ShowActivated = false };
        var renderer = new CpuBitmapRenderer(image);
        renderer.SetPointerVisible(false);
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
            var pixel = new byte[4];
            const int frames = 30;
            const int restartIndex = 20;
            double? restartMilliseconds = null;
            int width = 0, height = 0;
            for (int index = 0; index < frames + 5; index++)
            {
                token.ThrowIfCancellationRequested();
                if (index == 5) metrics = new();
                var captured = capture.Capture(50) ?? capture.CachedFrame() ?? throw new IOException("No captured desktop frame");
                width = captured.Width;
                height = captured.Height;
                var pixels = CaptureFrameRefresh.ReadPixels(capture, captured, ref readback);
                var payload = encoder.Encode(pixels, captured.Width, captured.Height, token);
                var frame = new MediaFrame(MediaCodec.H264444, index + 1, index * 333_333L,
                    captured.Width, captured.Height, true, false, 0, 0, CaptureMetadataCodec.Encode(captured.Metadata), payload);
                bool restart = restartDecoder && index == restartIndex;
                if (restart) decoder.TerminateChromaWorkerForVerification();
                var decoded = decoder.DecodePooled(frame) ?? throw new IOException("4:4:4 returned no decoded image");
                try
                {
                    var submission = window.Dispatcher.Invoke(() =>
                    {
                        double elapsed = renderer.Submit(decoded, out double lockMs);
                        if (image.Source is not BitmapSource bitmap || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
                            throw new IOException("WPF bitmap dimensions differ from the captured frame");
                        if (index == 0 || index == frames + 4)
                        {
                            int x = frame.Width / 2, y = frame.Height / 2;
                            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                            if (!pixel.AsSpan(0, 3).SequenceEqual(decoded.Pixels.AsSpan((y * frame.Width + x) * 4, 3)))
                                throw new IOException("WPF bitmap pixels differ from the decoded frame");
                        }
                        return (Elapsed: elapsed, LockMs: lockMs);
                    }, DispatcherPriority.Render, token);
                    if (index >= 5)
                    {
                        if (restart) restartMilliseconds = decoded.DecodeMilliseconds;
                        else metrics.Add("decode", decoded.DecodeMilliseconds);
                        metrics.Add("bitmap_submit", submission.Elapsed);
                        metrics.Add("bitmap_lock", submission.LockMs);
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
                $"PASS physical 4:4:4 WPF bitmap size={width}x{height} frames={result.Frames} fps={result.Frames / result.ElapsedSeconds:F2} capture_color={capture.ColorStatus}"));
            foreach (var stage in result.Stages)
                Console.WriteLine(FormattableString.Invariant($"{stage.Name} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
            if (restartMilliseconds is { } restartMs)
                Console.WriteLine(FormattableString.Invariant(
                    $"PASS physical 4:4:4 decoder restart retry_decode_ms={restartMs:F2} subsequent_frames={frames + 4 - restartIndex}"));
        }
    }
}
