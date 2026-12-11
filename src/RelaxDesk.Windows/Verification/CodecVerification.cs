using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Verification;

public static class CodecVerification
{
    public static void MeasureRuntimeBitrate(bool hardware)
    {
        const int width = 1280, height = 720, fps = 30;
        const int initialBitrate = 8_000_000, newBitrate = 2_000_000;
        const int blockSize = 8, warmupFrames = 90, measuredFrames = 90;
        using var runtime = MediaFoundationLifetime.TryStart();
        var pixels = new byte[width * height * 4];
        string name;
        int updateStatus;
        EncoderRateControl? immediateReadback;
        (int frames, double mbps, EncoderRateControl? readback) before, after, fresh;
        int frameIndex = 0;
        using (var encoder = new H264Encoder(null, width, height, hardware, fps, initialBitrate))
        {
            name = encoder.Name;
            before = Measure(encoder);
            updateStatus = encoder.SetBitrateStatus(newBitrate);
            immediateReadback = encoder.ReadRateControl();
            after = Measure(encoder);
        }
        frameIndex = 0;
        using (var encoder = new H264Encoder(null, width, height, hardware, fps, newBitrate))
        {
            if (encoder.Name != name) throw new IOException("The fresh bitrate control selected a different encoder");
            fresh = Measure(encoder);
        }
        if (!GraphicsDiagnostics.Resources().Empty) throw new IOException("Runtime bitrate probe leaked native resources");
        Console.WriteLine("runtime_bitrate " + JsonSerializer.Serialize(new
        {
            name, width, height, fps, initialBitrate, newBitrate, warmupFrames, measuredFrames,
            status = $"0x{updateStatus:X8}", immediateReadback,
            before = new { before.frames, before.mbps, before.readback },
            after = new { after.frames, after.mbps, after.readback },
            fresh = new { fresh.frames, fresh.mbps, fresh.readback }
        }));

        (int frames, double mbps, EncoderRateControl? readback) Measure(H264Encoder encoder)
        {
            // Replay the same changing image workload for every rate and encoder instance.
            var random = new Random(1234);
            long bytes = 0;
            int frames = 0;
            for (int sample = 0; sample < warmupFrames + measuredFrames; sample++)
            {
                for (int y = 0; y < height; y += blockSize)
                for (int x = 0; x < width; x += blockSize)
                {
                    byte light = (byte)random.Next(16, 236);
                    for (int row = y; row < y + blockSize; row++)
                        pixels.AsSpan((row * width + x) * 4, blockSize * 4).Fill(light);
                }
                var packet = encoder.EncodeBgra(pixels, frameIndex++ * 10_000_000L / fps, forceKeyFrame: sample == 0);
                if (sample < warmupFrames || packet is null) continue;
                frames++;
                bytes += packet.Data.Length;
            }
            if (frames == 0) throw new IOException("Runtime bitrate probe received no encoded frames");
            return (frames, bytes * 8d * fps / measuredFrames / 1_000_000, encoder.ReadRateControl());
        }
    }

    public static async Task MeasureEncoderLifetimeWithRuntime(bool submitFrames)
    {
        using var runtime = MediaFoundationLifetime.TryStart() ?? throw new IOException("Media Foundation could not start");
        await MeasureEncoderLifetime(submitFrames, sameThread: true).ConfigureAwait(false);
    }

    public static async Task MeasureEncoderLifetime(bool submitFrames, bool sameThread)
    {
        const int width = 640, height = 360, iterations = 30;
        using var process = Process.GetCurrentProcess();
        byte[]? pixels = submitFrames ? Pattern(width, height, 0) : null;
        Console.WriteLine($"encoder_lifetime stage=before handles={process.HandleCount} threads={process.Threads.Count}");
        if (sameThread)
        {
            await Task.Factory.StartNew(() =>
            {
                for (int iteration = 1; iteration <= iterations; iteration++)
                {
                    Encode();
                    Sample(iteration);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        else
        {
            for (int iteration = 1; iteration <= iterations; iteration++)
            {
                await Task.Factory.StartNew(Encode, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                    .ConfigureAwait(false);
                Sample(iteration);
            }
        }
        await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        process.Refresh();
        Console.WriteLine($"PASS encoder lifetime submit={submitFrames} same_thread={sameThread} cycles={iterations} idle_handles={process.HandleCount} idle_threads={process.Threads.Count}");

        void Encode()
        {
            using var encoder = new H264Encoder(null, width, height, hardware: true);
            if (pixels is null) return;
            int encoded = 0;
            for (int frame = 0; frame < 4; frame++)
                if (encoder.EncodeBgra(pixels, frame * 333333L, forceKeyFrame: frame == 0) is not null) encoded++;
            if (encoded == 0) throw new InvalidDataException("Hardware encoder produced no frames");
        }

        void Sample(int iteration)
        {
            if (!GraphicsDiagnostics.Resources().Empty)
                throw new InvalidOperationException($"Native encoder resources remain after iteration {iteration}");
            process.Refresh();
            Console.WriteLine($"encoder_lifetime iteration={iteration} handles={process.HandleCount} threads={process.Threads.Count}");
        }
    }

    private static void StampTemporalMarker(byte[] pixels, int width, int index)
    {
        for (int y = 8; y < 72; y++) for (int x = 16; x < 80; x++)
        {
            int at = (y * width + x) * 4; pixels[at] = (byte)(index % 2 == 0 ? 32 : 220); pixels[at + 1] = (byte)(40 + index * 31 % 180); pixels[at + 2] = (byte)(40 + index * 73 % 180);
        }
    }
    // Synthetic codec validation is deliberately independent of screen capture and remote input.
    public static void Run(bool hardware, int width = 1280, int height = 720, bool hevc = false)
    {
        using var encoder = new H264Encoder(null, width, height, hardware, hevc: hevc);
        using var decoder = new H264Decoder(width, height, hardware, hevc: hevc);
        var encode = new List<double>(); var decode = new List<double>();
        long bytes = 0; int decoded = 0; double squared = 0; long compared = 0;
        for (int index = 0; index < 60; index++)
        {
            byte[] pixels = Pattern(width, height, index);
            // A per-frame marker catches stale GPU uploads/conversions that static-band PSNR cannot detect.
            StampTemporalMarker(pixels, width, index);
            var timer = Stopwatch.StartNew();
            EncodedVideo? packet;
            try { packet = encoder.EncodeBgra(pixels, index * 333333L, forceKeyFrame: hevc && index == 0); }
            catch (ExternalException e) { throw new InvalidDataException($"Encode failed at synthetic frame {index}: {e.Message}", e); }
            encode.Add(timer.Elapsed.TotalMilliseconds);
            if (packet is null) continue;
            if (packet.Timestamp != index * 333333L) throw new InvalidDataException("Encoder added sample delay/reordering despite low-latency request");
            bytes += packet.Data.Length; timer.Restart();
            byte[]? output;
            try { output = decoder.Decode(packet.Data, packet.Timestamp); }
            catch (ExternalException e) { throw new InvalidDataException($"Decode failed at synthetic frame {index}, bytes={packet.Data.Length}, keyframe={packet.KeyFrame}: {e.Message}", e); }
            decode.Add(timer.Elapsed.TotalMilliseconds);
            if (output is null) continue;
            int marker = (40 * width + 48) * 4;
            for (int c = 0; c < 3; c++) if (Math.Abs(pixels[marker + c] - output[marker + c]) > 25) throw new InvalidDataException($"Stale/corrupt temporal marker at frame {index}; hardware={hardware}");
            decoded++;
            // Stable color bands are compared away from the moving square/4:2:0 boundaries.
            for (int y = 100; y < height - 100; y += 13)
                for (int x = 400; x < width - 100; x += 17)
                    for (int c = 0; c < 3; c++)
                    {
                        int at = (y * width + x) * 4 + c;
                        int difference = pixels[at] - output[at];
                        squared += difference * difference; compared++;
                    }
        }
        if (decoded < 50 || compared == 0) throw new InvalidDataException($"Insufficient decoded frames: {decoded}");
        double psnr = 10 * Math.Log10(255 * 255 / Math.Max(squared / compared, 0.000001));
        if (psnr < 25) throw new InvalidDataException($"Decoded color PSNR too low: {psnr:F2}");
        encode.Sort(); decode.Sort();
        Console.WriteLine($"PASS synthetic {(hevc ? "HEVC" : "H264")} hardware_encode={hardware} hardware_decode={decoder.Hardware} resolution={width}x{height} encoded={encode.Count} decoded={decoded} temporal_marker_verified={decoded} encode_p50_ms={Percentile(encode, .50):F2} encode_p95_ms={Percentile(encode, .95):F2} decode_p50_ms={Percentile(decode, .50):F2} decode_p95_ms={Percentile(decode, .95):F2} encoded_bytes={bytes} sampled_psnr_db={psnr:F2}");
    }
    public static void Compare1080P()
    {
        var encode = new List<double>(); var decode = new List<double>(); long bytes = 0;
        for (int i = 0; i < 60; i++)
        {
            byte[] pixels = Pattern(1920, 1080, i); StampTemporalMarker(pixels, 1920, i); var timer = Stopwatch.StartNew();
            using var output = new MemoryStream(); using (var zip = new DeflateStream(output, CompressionLevel.Fastest, true)) zip.Write(pixels);
            encode.Add(timer.Elapsed.TotalMilliseconds); bytes += output.Length; output.Position = 0; timer.Restart();
            using var unzip = new DeflateStream(output, CompressionMode.Decompress); byte[] decoded = new byte[pixels.Length]; unzip.ReadExactly(decoded);
            decode.Add(timer.Elapsed.TotalMilliseconds); if (!pixels.AsSpan().SequenceEqual(decoded)) throw new InvalidDataException("Lossless baseline mismatch");
        }
        encode.Sort(); decode.Sort();
        Console.WriteLine($"PASS synthetic Deflate baseline capture_excluded=true resolution=1920x1080 n=60 encode_p50_ms={Percentile(encode, .5):F2} encode_p95_ms={Percentile(encode, .95):F2} decode_p50_ms={Percentile(decode, .5):F2} decode_p95_ms={Percentile(decode, .95):F2} encoded_bytes={bytes} lossless=true");
        Run(false, 1920, 1080); Run(true, 1920, 1080);
    }
    public static double Percentile(List<double> sorted, double quantile) => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * quantile) - 1, 0, sorted.Count - 1)];

    public static void MeasurePaced(bool hardware, int width, int height)
    {
        const int bitrate = 8_000_000, seconds = 5;
        // Prepare identical changing input before starting either measurement.
        var frames = Enumerable.Range(0, 12).Select(index =>
        {
            byte[] pixels = Pattern(width, height, index * 11);
            StampTemporalMarker(pixels, width, index);
            return pixels;
        }).ToArray();
        using var process = Process.GetCurrentProcess();
        foreach (int fps in new[] { 30, 60 })
        {
            using var encoder = new H264Encoder(null, width, height, hardware, fps, bitrate, gopSeconds: 1);
            int submitted = fps * seconds, outputs = 0, overruns = 0, keyframes = 0;
            long bytes = 0;
            var calls = new List<double>(submitted);
            var lateness = new List<double>(submitted);
            for (int i = 0; i < fps; i++)
                _ = Encode(i);
            process.Refresh();
            var cpuStart = process.TotalProcessorTime;
            var elapsed = Stopwatch.StartNew();
            for (int i = 0; i < submitted; i++)
            {
                double deadline = i * 1000d / fps;
                double delay = deadline - elapsed.Elapsed.TotalMilliseconds;
                if (delay >= 1) Thread.Sleep((int)delay);
                double callStart = elapsed.Elapsed.TotalMilliseconds;
                var packet = Encode(fps + i);
                double callMs = elapsed.Elapsed.TotalMilliseconds - callStart;
                calls.Add(callMs);
                lateness.Add(Math.Max(0, callStart - deadline));
                if (callMs > 1000d / fps) overruns++;
                if (packet is null) continue;
                outputs++;
                if (packet.KeyFrame) keyframes++;
                bytes += packet.Data.Length;
            }
            elapsed.Stop();
            process.Refresh();
            double cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
            if (outputs != submitted || keyframes == 0 || bytes == 0)
                throw new InvalidDataException($"Encoder did not emit every paced sample. {fps} FPS, {outputs}/{submitted} frames, {keyframes} keyframes.");
            calls.Sort();
            lateness.Sort();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode = hardware ? "hardware" : "software", encoder = encoder.Name, width, height, targetFps = fps,
                targetBitrate = bitrate, gopFrames = encoder.ReadGopFrames(), submitted, outputs, keyframes, overruns,
                actualFps = outputs / elapsed.Elapsed.TotalSeconds, wallMs = elapsed.Elapsed.TotalMilliseconds,
                processCpuMs = cpuMs, processCpuPercentOneCore = 100 * cpuMs / elapsed.Elapsed.TotalMilliseconds,
                encodeP50Ms = Percentile(calls, .50), encodeP95Ms = Percentile(calls, .95),
                startLateP95Ms = Percentile(lateness, .95), bytes
            }));

            EncodedVideo? Encode(int index) => encoder.EncodeBgra(frames[index % frames.Length],
                index * 10_000_000L / fps, forceKeyFrame: index % fps == 0);
        }
        if (!GraphicsDiagnostics.Resources().Empty) throw new InvalidOperationException("Paced codec benchmark leaked native resources");
    }

    public static byte[] Pattern(int width, int height, int frame)
    {
        byte[] pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int i = (y * width + x) * 4;
            pixels[i] = (byte)(50 + x / 160 * 16); pixels[i + 1] = (byte)(70 + y / 120 * 16); pixels[i + 2] = 160; pixels[i + 3] = 255;
            if (x >= frame % 200 && x < frame % 200 + 80 && y < 80) pixels[i + 2] = 50;
        }
        return pixels;
    }
}
