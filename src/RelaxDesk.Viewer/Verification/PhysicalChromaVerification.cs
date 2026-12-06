using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core;
using RelaxDesk.Windows;

namespace RelaxDesk.Viewer;

internal static class PhysicalChromaVerification
{
    public static void Run(Application app, bool restartDecoder = false, bool tlsLoopback = false, MediaCodec? motionCodec = null)
    {
        var image = new Image();
        var motion = motionCodec is not null ? new OfficeMotionCaptureFixture() : null;
        var window = new Window { Title = motion is null ? "RelaxDesk 4:4:4 display verification" : "RelaxDesk motion capture verification", Width = 800, Height = 500,
            Content = motion is null ? image : motion, ShowActivated = false };
        if (motion is not null)
        {
            WindowsSessionAccess.EnsureAllowed();
            // Use software composition for the synthetic desktop source.
            System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            window.WindowStyle = WindowStyle.None;
            window.ResizeMode = ResizeMode.NoResize;
            window.Left = 0;
            window.Top = 0;
            window.Width = SystemParameters.PrimaryScreenWidth;
            window.Height = SystemParameters.PrimaryScreenHeight;
            window.ShowInTaskbar = false;
            window.Topmost = true;
        }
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
            try
            {
                if (motion is not null) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await Task.Run(Verify);
            }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
            finally { renderer.Clear(); finished = true; window.Close(); app.Shutdown(Environment.ExitCode); }
        };
        app.Run(window);

        void Verify()
        {
            WindowsSessionAccess.EnsureAllowed();
            if (!tlsLoopback)
            {
                VerifyFrames();
                return;
            }

            var token = deadline.Token;
            using var certificate = SessionCertificate.Create();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            listener.Start(1);
            var connect = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            using var server = listener.AcceptTcpClientAsync(token).AsTask().GetAwaiter().GetResult();
            connect.GetAwaiter().GetResult();
            listener.Stop();
            server.NoDelay = true;
            using var receiver = new SslStream(client.GetStream(), false, (_, peer, _, _) =>
                peer is not null && peer.GetRawCertData().AsSpan().SequenceEqual(certificate.RawData));
            using var sender = new SslStream(server.GetStream());
            Task.WhenAll(sender.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token),
                receiver.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, token)).GetAwaiter().GetResult();
            VerifyFrames(new TcpTlsVideoChannel(sender, displayGeneration: true, videoGeneration: true),
                new TcpTlsVideoChannel(receiver, displayGeneration: true, videoGeneration: true));
            if (motion is not null)
            {
                if (!GraphicsDiagnostics.Resources().Empty)
                    throw new IOException("Native motion-capture resources were retained after closing the pipeline");
                Console.WriteLine("PASS physical motion native resources released");
            }
        }

        void VerifyFrames(TcpTlsVideoChannel? sender = null, TcpTlsVideoChannel? receiver = null)
        {
            // The capture is thread-owned. Keep all capture operations on this worker.
            var token = deadline.Token;
            MediaCodec mediaCodec = motionCodec ?? MediaCodec.H264444;
            var codec = mediaCodec == MediaCodec.H264444
                ? H264444Codec.Probe(true, token) ?? throw new IOException("FFmpeg 4:4:4 is unavailable") : null;
            DisplayInfo? display = null;
            (int X, int Y)[]? markerCenters = null;
            if (motion is not null)
            {
                var screenPoints = window.Dispatcher.Invoke(motion.ReadMarkerCenters, DispatcherPriority.Render, token);
                display = WindowsDisplays.Enumerate(false).Single(item =>
                    screenPoints.All(point => point.X >= item.Bounds.X && point.X < item.Bounds.Right &&
                        point.Y >= item.Bounds.Y && point.Y < item.Bounds.Bottom));
                markerCenters = screenPoints.Select(point => ((int)point.X - display.Bounds.X, (int)point.Y - display.Bounds.Y)).ToArray();
            }
            using var capture = new DxgiCaptureBackend(display?.Id);
            using var encoder = codec?.CreateEncoder();
            using var h264 = mediaCodec == MediaCodec.H264
                ? new H264Encoder(capture, display!.Bounds.Width, display.Bounds.Height, hardware: true) : null;
            using var decoder = new MediaDecoder(() => throw new IOException("Unexpected keyframe request"),
                highChroma: codec, cancellation: token);
            var metrics = new PipelineMetrics();
            byte[]? readback = null;
            var pixel = new byte[4];
            const int frames = 30;
            const int restartIndex = 20;
            double? restartMilliseconds = null;
            int width = 0, height = 0;
            int freshFrames = 0, hardwareDecodedFrames = 0;
            int captureWaitMilliseconds = tlsLoopback ? 16 : 50;
            for (int index = 0; index < frames + 5; index++)
            {
                token.ThrowIfCancellationRequested();
                if (index == 5) metrics = new();
                int sequence = index + 1;
                long paintRequested = Stopwatch.GetTimestamp();
                if (motion is not null)
                    window.Dispatcher.Invoke(() => motion.ShowFrame(sequence), DispatcherPriority.Render, token);
                long captureStarted = Stopwatch.GetTimestamp();
                CapturedFrame? fresh;
                CapturedFrame captured;
                byte[] pixels;
                double readbackMilliseconds = 0;
                if (markerCenters is null)
                {
                    fresh = capture.Capture(captureWaitMilliseconds);
                    captured = fresh ?? capture.CachedFrame() ?? throw new IOException("No captured desktop frame");
                    pixels = CaptureFrameRefresh.ReadPixels(capture, captured, ref readback);
                }
                else
                {
                    (captured, pixels, readbackMilliseconds) = ReadMotionFrame(capture, display!.Bounds, markerCenters,
                        sequence, captureWaitMilliseconds, token, ref readback);
                    fresh = captured;
                }
                width = captured.Width;
                height = captured.Height;
                double captureMilliseconds = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
                long encodeStarted = Stopwatch.GetTimestamp();
                long timestamp = index * 333_333L;
                var encoded = encoder is not null
                    ? new EncodedVideo(encoder.Encode(pixels, width, height, token), true, timestamp)
                    : h264!.EncodeGpu(timestamp, index == 0) ?? throw new IOException("H.264 encoder returned no packet for the current desktop frame");
                if (encoded.Timestamp != timestamp)
                    throw new IOException("Video encoder output timestamp differs from the current desktop frame");
                double encodeMilliseconds = Stopwatch.GetElapsedTime(encodeStarted).TotalMilliseconds;
                var frame = new MediaFrame(mediaCodec, sequence, timestamp,
                    width, height, encoded.KeyFrame, h264?.Hardware == true, 0, 0, CaptureMetadataCodec.Encode(captured.Metadata), encoded.Data,
                    DisplayGeneration: 1, VideoGeneration: 1);
                double transferMilliseconds = 0;
                if (sender is not null && receiver is not null)
                {
                    long transferStarted = Stopwatch.GetTimestamp();
                    var pending = receiver.Read(token);
                    try
                    {
                        sender.Write(frame, token).GetAwaiter().GetResult();
                        frame = pending.GetAwaiter().GetResult();
                    }
                    catch
                    {
                        deadline.Cancel();
                        // Join the peer read while preserving the original failure.
                        try { pending.GetAwaiter().GetResult(); } catch { }
                        throw;
                    }
                    transferMilliseconds = Stopwatch.GetElapsedTime(transferStarted).TotalMilliseconds;
                    if (frame.Sequence != sequence || frame.Codec != mediaCodec ||
                        frame.DisplayGeneration != 1 || frame.VideoGeneration != 1 ||
                        frame.Width != width || frame.Height != height || frame.Timestamp100ns != timestamp ||
                        frame.KeyFrame != encoded.KeyFrame || frame.HardwareEncoded != (h264?.Hardware == true) ||
                        !frame.Data.AsSpan().SequenceEqual(encoded.Data))
                        throw new IOException("Unexpected physical TLS frame");
                }
                bool restart = restartDecoder && index == restartIndex;
                if (restart) decoder.TerminateChromaWorkerForVerification();
                var decoded = decoder.DecodePooled(frame) ?? throw new IOException("Video decoder returned no image");
                try
                {
                    if (markerCenters is not null && OfficeMotionCaptureFixture.ReadSequence(decoded.Pixels, width, markerCenters) != sequence)
                        throw new IOException($"Decoded bitmap did not contain desktop marker {sequence}");
                    var submission = window.Dispatcher.Invoke(() =>
                    {
                        double elapsed = renderer.Submit(decoded, out double lockMs);
                        long submitted = Stopwatch.GetTimestamp();
                        if (image.Source is not BitmapSource bitmap || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
                            throw new IOException("WPF bitmap dimensions differ from the captured frame");
                        if (markerCenters is not null)
                        {
                            foreach (var (x, y) in markerCenters)
                            {
                                bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                                if (!pixel.AsSpan(0, 3).SequenceEqual(decoded.Pixels.AsSpan((y * frame.Width + x) * 4, 3)))
                                    throw new IOException("WPF bitmap marker differs from the decoded frame");
                            }
                        }
                        else if (index == 0 || index == frames + 4)
                        {
                            int x = frame.Width / 2, y = frame.Height / 2;
                            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                            if (!pixel.AsSpan(0, 3).SequenceEqual(decoded.Pixels.AsSpan((y * frame.Width + x) * 4, 3)))
                                throw new IOException("WPF bitmap pixels differ from the decoded frame");
                        }
                        return (Elapsed: elapsed, LockMs: lockMs, At: submitted);
                    }, DispatcherPriority.Render, token);
                    if (index >= 5)
                    {
                        if (decoded.HardwareDecoded) hardwareDecodedFrames++;
                        if (restart) restartMilliseconds = decoded.DecodeMilliseconds;
                        else metrics.Add("decode", decoded.DecodeMilliseconds);
                        metrics.Add("bitmap_submit", submission.Elapsed);
                        metrics.Add("bitmap_lock", submission.LockMs);
                        if (tlsLoopback)
                        {
                            if (fresh is not null) freshFrames++;
                            metrics.Add("capture", captureMilliseconds);
                            metrics.Add("encode", encodeMilliseconds);
                            metrics.Add("tls_transfer", transferMilliseconds);
                            metrics.Add("capture_to_submit", Stopwatch.GetElapsedTime(captureStarted, submission.At).TotalMilliseconds);
                            if (motion is not null)
                            {
                                metrics.Add("validation_readback", readbackMilliseconds);
                                metrics.Add("paint_request_to_submit", Stopwatch.GetElapsedTime(paintRequested, submission.At).TotalMilliseconds);
                            }
                        }
                        metrics.Frame(encoded.Data.Length);
                    }
                }
                finally
                {
                    if (!renderer.IsRetaining(decoded)) decoded.Dispose();
                }
            }
            var result = metrics.Snapshot(0, 0);
            if (motion is not null)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"PASS physical motion codec={mediaCodec} size={width}x{height} fresh={freshFrames} frames={result.Frames} fps={result.Frames / result.ElapsedSeconds:F2} payload_bytes={result.ApplicationBytes} hardware_decode_frames={hardwareDecodedFrames} capture_color={capture.ColorStatus}"));
                Console.WriteLine($"motion_encoder={h264?.Name ?? "FFmpeg libx264rgb"}");
            }
            else
                Console.WriteLine(FormattableString.Invariant(
                    $"PASS physical 4:4:4 WPF bitmap size={width}x{height} frames={result.Frames} fps={result.Frames / result.ElapsedSeconds:F2} capture_color={capture.ColorStatus}"));
            if (tlsLoopback && motion is null)
                Console.WriteLine($"PASS physical 4:4:4 frames crossed pinned TLS and reached WPF backend={capture.Name} capture_wait_ms={captureWaitMilliseconds} fresh={freshFrames} cached={result.Frames - freshFrames}");
            foreach (var stage in result.Stages)
                Console.WriteLine(FormattableString.Invariant($"{stage.Name} p50_ms={stage.P50Milliseconds:F2} p95_ms={stage.P95Milliseconds:F2}"));
            if (restartMilliseconds is { } restartMs)
                Console.WriteLine(FormattableString.Invariant(
                    $"PASS physical 4:4:4 decoder restart retry_decode_ms={restartMs:F2} subsequent_frames={frames + 4 - restartIndex}"));
        }
    }

    static (CapturedFrame Frame, byte[] Pixels, double ReadbackMs) ReadMotionFrame(DxgiCaptureBackend capture,
        DisplayBounds bounds, (int X, int Y)[] markerCenters, int sequence, int captureWaitMilliseconds, CancellationToken ct,
        ref byte[]? readback)
    {
        long started = Stopwatch.GetTimestamp();
        int observed = 0, lastMarker = -1;
        double readbackMs = 0;
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2))
        {
            ct.ThrowIfCancellationRequested();
            if (capture.Capture(captureWaitMilliseconds) is not { } fresh) continue;
            observed++;
            if (fresh.Width != bounds.Width || fresh.Height != bounds.Height)
                throw new IOException("Selected desktop changed dimensions during motion capture");
            long readbackStarted = Stopwatch.GetTimestamp();
            var pixels = CaptureFrameRefresh.ReadPixels(capture, fresh, ref readback);
            readbackMs += Stopwatch.GetElapsedTime(readbackStarted).TotalMilliseconds;
            lastMarker = OfficeMotionCaptureFixture.ReadSequence(pixels, fresh.Width, markerCenters);
            if (lastMarker == sequence) return (fresh, pixels, readbackMs);
        }
        throw new IOException($"Physical capture did not see marker {sequence} in {observed} fresh frames (last marker {lastMarker})");
    }
}
