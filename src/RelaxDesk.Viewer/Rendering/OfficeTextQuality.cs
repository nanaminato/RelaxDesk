using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

internal static partial class OfficeTextQuality
{
    private const int Width = 1280, Height = 720, Frames = 24;

    public sealed record TextQualityMetrics(
        double LumaMae,
        double LumaPsnrDb,
        double ChromaMae,
        double NeutralBleedMean,
        int NeutralBleedOutliers,
        double DarkCoreSatMean,
        double ColoredSyntaxErr,
        double EdgeSharpnessRatio,
        int HorizontalEdgeSamples,
        double MeanHorizontalEdgeError,
        int ColoredPixelSamples,
        double MeanColorError);

    public sealed record CodecPathSample(
        string PathName,
        string Resolution,
        int Dpi,
        int BitrateBps,
        int FramesEncoded,
        long TotalEncodedBytes,
        double EncodeMsPerFrame,
        double DecodeOrRenderMsPerFrame,
        ulong CpuReadbackBytes,
        TextQualityMetrics Metrics);

    public sealed record ViewportScaleSample(
        string Mode,
        int Zoom,
        int SourceWidth,
        int SourceHeight,
        int ClientWidth,
        int ClientHeight,
        double RenderMs,
        TextQualityMetrics Metrics);

    public static void Run(bool hardware, bool scrolling = false)
    {
        var reference = RenderReference();
        Task.Run(() => Measure(reference, hardware, scrolling)).GetAwaiter().GetResult();
    }

    public static void ExportReference(string path) => SaveBgraPng(path, RenderReference(), Width, Height);

    private static void Measure(byte[] reference, bool hardware, bool scrolling)
    {
        const int gradientWidth = 256, gradientHeight = 128;
        int gradientX = Width - gradientWidth, gradientY = Height - gradientHeight;
        byte[] source = scrolling ? new byte[reference.Length] : reference;
        void Prepare(int index)
        {
            if (!scrolling) return;
            int stride = Width * 4, offset = index * 6 % Height * stride;
            reference.AsSpan(offset).CopyTo(source);
            reference.AsSpan(0, offset).CopyTo(source.AsSpan(reference.Length - offset));
            for (int y = gradientY; y < Height; y++)
                for (int x = gradientX; x < Width; x++)
                {
                    int position = (y * Width + x) * 4;
                    byte level = (byte)(16 + (x - gradientX) * 48 / gradientWidth);
                    source[position] = source[position + 1] = source[position + 2] = level;
                    source[position + 3] = 255;
                }
        }
        foreach (int bitrate in new[] { 2_000_000, 4_000_000, 6_000_000, 8_000_000 })
        {
            using var encoder = new H264Encoder(null, Width, Height, hardware, fps: 30, bitrate: bitrate);
            using var decoder = new H264Decoder(Width, Height, hardware && !scrolling);
            byte[]? decoded = null;
            long encodedBytes = 0;
            int outputFrames = 0;
            int lastDecodedIndex = -1;
            for (int index = 0; index < Frames; index++)
            {
                Prepare(index);
                long timestamp = index * 10_000_000L / 30;
                if (encoder.EncodeBgra(source, timestamp, index == 0) is not { } packet) continue;
                if (scrolling && packet.Timestamp != timestamp) throw new InvalidDataException("Unexpected scroll test frame timestamp");
                encodedBytes += packet.Data.Length;
                if (decoder.Decode(packet.Data, packet.Timestamp) is not { } pixels) continue;
                decoded = pixels;
                lastDecodedIndex = index;
                outputFrames++;
            }
            if (decoded is null || outputFrames < Frames / 2) throw new InvalidOperationException("Insufficient decoded office text samples");
            Prepare(lastDecodedIndex);
            var metrics = EvaluateMetrics(source, decoded, Width, Height);
            double? gradientMae = null;
            int? gradientLevels = null;
            if (scrolling)
            {
                int row = (gradientY + gradientHeight / 2) * Width * 4;
                var ramp = Enumerable.Range(gradientX + 4, gradientWidth - 8).Select(x => row + x * 4).ToArray();
                double Luma(int i) => 0.0722 * decoded[i] + 0.7152 * decoded[i + 1] + 0.2126 * decoded[i + 2];
                gradientMae = ramp.Average(i => Math.Abs(source[i] - Luma(i)));
                gradientLevels = ramp.Select(i => (int)Math.Round(Luma(i))).Distinct().Count();
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                encoder = encoder.Name, hardware, decoderHardware = decoder.Hardware, targetBitsPerSecond = bitrate, outputFrames, encodedBytes,
                metrics.HorizontalEdgeSamples, metrics.MeanHorizontalEdgeError, metrics.ColoredPixelSamples, metrics.MeanColorError,
                metrics.LumaPsnrDb, metrics.NeutralBleedMean, metrics.NeutralBleedOutliers, metrics.DarkCoreSatMean, metrics.EdgeSharpnessRatio,
                scrolling, gradientMae, gradientLevels
            }));
        }
        if (!GraphicsDiagnostics.Resources().Empty) throw new InvalidOperationException("Office text codec resources leaked");
    }

    public static void RunSuite(string outputDirectory)
    {
        string outDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outDir);
        string stagesDir = Path.Combine(outDir, "stages");
        string cropsDir = Path.Combine(outDir, "crops");
        Directory.CreateDirectory(stagesDir);
        Directory.CreateDirectory(cropsDir);

        // 1. Hardware & Environment Capabilities Probe (without bypassing session/desktop boundaries)
        string captureDiagJson = GraphicsDiagnostics.CaptureJson();
        string codecCapsJson = GraphicsDiagnostics.CodecCapabilitiesJson();
        string liveCaptureStatus = Task.Run(() => ProbeLiveDesktopCapture(stagesDir)).GetAwaiter().GetResult();

        // 2. Stage-by-Stage & Before/After Color Conversion Isolation on Authentic Win32 ClearType 1920x1080
        var ref1080 = RenderWin32ClearTypeDesktop(1920, 1080, 96);
        SaveBgraPng(Path.Combine(stagesDir, "01_capture_source_bgra.png"), ref1080, 1920, 1080);

        var (_, legacyGpuColorBgra) = Task.Run(() => GraphicsDiagnostics.ColorConvertRoundtripForTest(ref1080, 1920, 1080, hardware: true, optimized: false)).GetAwaiter().GetResult();
        var (optNv12, optGpuColorBgra) = Task.Run(() => GraphicsDiagnostics.ColorConvertRoundtripForTest(ref1080, 1920, 1080, hardware: true, optimized: true)).GetAwaiter().GetResult();
        var (_, legacyCpuColorBgra) = GraphicsDiagnostics.ColorConvertRoundtripForTest(ref1080, 1920, 1080, hardware: false, optimized: false);
        var (_, optCpuColorBgra) = GraphicsDiagnostics.ColorConvertRoundtripForTest(ref1080, 1920, 1080, hardware: false, optimized: true);

        SaveBgraPng(Path.Combine(stagesDir, "02_color_converted_nv12_legacy_gpu.png"), legacyGpuColorBgra, 1920, 1080);
        SaveBgraPng(Path.Combine(stagesDir, "02_color_converted_nv12_optimized_gpu.png"), optGpuColorBgra, 1920, 1080);
        SaveNv12PlaneSheetPng(Path.Combine(stagesDir, "02b_nv12_planes_visualized.png"), optNv12, 1920, 1080);

        var legacyGpuColorMetrics = EvaluateMetrics(ref1080, legacyGpuColorBgra, 1920, 1080);
        var optGpuColorMetrics = EvaluateMetrics(ref1080, optGpuColorBgra, 1920, 1080);
        var legacyCpuColorMetrics = EvaluateMetrics(ref1080, legacyCpuColorBgra, 1920, 1080);
        var optCpuColorMetrics = EvaluateMetrics(ref1080, optCpuColorBgra, 1920, 1080);

        // 3. Save Stage 3 (Decoded H.264) & Stage 4 (Final D3D11 SwapChain Rendered Viewport) + 8x Magnified Pixel Crops
        var (decodedHw8M, renderedGpu1To1, renderedGpuFit) = Task.Run(() => RunStage3And4Capture(ref1080, 1920, 1080, 8_000_000)).GetAwaiter().GetResult();
        SaveBgraPng(Path.Combine(stagesDir, "03_decoded_h264_8mbps.png"), decodedHw8M, 1920, 1080);
        SaveBgraPng(Path.Combine(stagesDir, "04_final_rendered_d3d11_1to1.png"), renderedGpu1To1, 1920, 1080);
        SaveBgraPng(Path.Combine(stagesDir, "04b_final_rendered_d3d11_fit_1536x864.png"), renderedGpuFit, 1536, 864);

        SaveZoomedComparisonStripPng(
            Path.Combine(cropsDir, "crop_chinese_cleartype_8x.png"),
            1920, 1080, new Int32Rect(140, 8, 136, 38), zoomFactor: 8,
            ("Source ClearType", ref1080),
            ("Legacy VideoProcessor", legacyGpuColorBgra),
            ("Legacy CPU Nearest", legacyCpuColorBgra),
            ("Optimized HLSL 8Mbps", renderedGpu1To1));

        SaveZoomedComparisonStripPng(
            Path.Combine(cropsDir, "crop_dark_ide_code_8x.png"),
            1920, 1080, new Int32Rect(64, 548, 160, 38), zoomFactor: 8,
            ("Source ClearType", ref1080),
            ("Legacy VideoProcessor", legacyGpuColorBgra),
            ("Legacy CPU Nearest", legacyCpuColorBgra),
            ("Optimized HLSL 8Mbps", renderedGpu1To1));

        SaveZoomedComparisonStripPng(
            Path.Combine(cropsDir, "crop_office_sheet_8x.png"),
            1920, 1080, new Int32Rect(960, 28, 140, 46), zoomFactor: 8,
            ("Source ClearType", ref1080),
            ("Legacy VideoProcessor", legacyGpuColorBgra),
            ("Legacy CPU Nearest", legacyCpuColorBgra),
            ("Optimized HLSL 8Mbps", renderedGpu1To1));

        // 4. Full Multi-Codec / Multi-Resolution / Multi-DPI / Multi-Bitrate Matrix
        var codecMatrix = new List<CodecPathSample> { MeasureDeflateBgra(ref1080, 1920, 1080, 96) };
        foreach (int bitrate in new[] { 2_000_000, 4_000_000, 8_000_000, 16_000_000 })
        {
            codecMatrix.Add(Task.Run(() => MeasureH264GpuRenderPath(ref1080, 1920, 1080, 96, bitrate)).GetAwaiter().GetResult());
            codecMatrix.Add(Task.Run(() => MeasureH264CpuDecodePath(ref1080, 1920, 1080, 96, hardwareEncode: true, hardwareDecode: true, bitrate)).GetAwaiter().GetResult());
            codecMatrix.Add(Task.Run(() => MeasureH264CpuDecodePath(ref1080, 1920, 1080, 96, hardwareEncode: false, hardwareDecode: false, bitrate)).GetAwaiter().GetResult());
        }
        codecMatrix.Add(Task.Run(() => MeasureHybridRegionPatchOn1080p(ref1080, 1920, 1080, 96)).GetAwaiter().GetResult());

        (int W, int H, int Dpi, bool WpfSource, string Label)[] dpiCases =
        [
            (1280, 720, 96, false, "1280x720_GDI_ClearType"),
            (1920, 1080, 120, false, "1920x1080_125pct_DPI120"),
            (1920, 1080, 144, false, "1920x1080_150pct_DPI144"),
            (2560, 1440, 144, false, "2560x1440_150pct_DPI144"),
            (1920, 1080, 96, true, "1920x1080_WPF_DirectWrite")
        ];
        foreach (var c in dpiCases)
        {
            byte[] scene = c.WpfSource ? RenderWpfDirectWriteDesktop(c.W, c.H, c.Dpi) : RenderWin32ClearTypeDesktop(c.W, c.H, c.Dpi);
            codecMatrix.Add(Task.Run(() => MeasureH264GpuRenderPath(scene, c.W, c.H, c.Dpi, 8_000_000, c.Label)).GetAwaiter().GetResult());
        }

        // 5. Static Screen High-Quality Refresh (Sudden Window/Tab Switch -> 0 Settle Frames vs 6 Progressive P-Frames)
        var (settle0Metrics, settle6Metrics, transBytes, settleExtraBytes, settle0Bgra, settle6Bgra) =
            Task.Run(() => MeasureStaticSettleTransition(ref1080, 1920, 1080, 8_000_000)).GetAwaiter().GetResult();
        SaveZoomedComparisonStripPng(
            Path.Combine(cropsDir, "crop_static_settle_transition_8x.png"),
            1920, 1080, new Int32Rect(140, 8, 136, 38), zoomFactor: 8,
            ("Source ClearType", ref1080),
            ("TabSwitch Freeze (0 Settle)", settle0Bgra),
            ("Progressive Settle (+6 P)", settle6Bgra));

        // 6. Client Viewport Scaling Matrix
        var viewportMatrix = Task.Run(() => MeasureViewportScalingMatrix(ref1080, 1920, 1080)).GetAwaiter().GetResult();

        if (!GraphicsDiagnostics.Resources().Empty)
            throw new InvalidOperationException("Native graphics resources leaked during text quality suite");

        var summary = new
        {
            generatedAtUtc = DateTimeOffset.UtcNow,
            liveCaptureStatus,
            captureDiagnostics = JsonSerializer.Deserialize<JsonElement>(captureDiagJson),
            codecCapabilities = JsonSerializer.Deserialize<JsonElement>(codecCapsJson),
            stage2ColorConversion1080p = new
            {
                legacyGpuVideoProcessor = legacyGpuColorMetrics,
                optimizedGpuHlsl = optGpuColorMetrics,
                legacyCpuNearest = legacyCpuColorMetrics,
                optimizedCpuBilateral = optCpuColorMetrics
            },
            staticSettle8MbpsTabSwitch = new
            {
                transitionFrameBytes = transBytes,
                sixSettlePFramesBytes = settleExtraBytes,
                beforeSettle0Frames = settle0Metrics,
                afterSettle6Frames = settle6Metrics
            },
            codecAndDpiMatrix = codecMatrix,
            viewportScalingMatrix = viewportMatrix
        };

        string summaryPath = Path.Combine(outDir, "summary.json");
        File.WriteAllText(summaryPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        string reportPath = Path.Combine(outDir, "report.md");
        File.WriteAllText(reportPath, BuildMarkdownReport(liveCaptureStatus, codecCapsJson, legacyGpuColorMetrics, optGpuColorMetrics, legacyCpuColorMetrics, optCpuColorMetrics, settle0Metrics, settle6Metrics, transBytes, settleExtraBytes, codecMatrix, viewportMatrix), Encoding.UTF8);

        if (optGpuColorMetrics.NeutralBleedOutliers >= legacyGpuColorMetrics.NeutralBleedOutliers * 0.70 ||
            optGpuColorMetrics.NeutralBleedMean >= legacyGpuColorMetrics.NeutralBleedMean * 0.75)
            throw new InvalidDataException("GPU HLSL ClearType fringe reduction regressed against baseline VideoProcessorBlt");
        if (optCpuColorMetrics.NeutralBleedOutliers >= legacyCpuColorMetrics.NeutralBleedOutliers * 0.60)
            throw new InvalidDataException("CPU bilateral NV12 conversion did not outperform legacy nearest-neighbor");
        if (settle6Metrics.LumaPsnrDb <= settle0Metrics.LumaPsnrDb + 3.0)
            throw new InvalidDataException("Progressive static P-frame settle did not materially improve post-motion text PSNR");

        Console.WriteLine($"PASS RelaxDesk text quality quantitative suite: stages={stagesDir} crops={cropsDir} summary={summaryPath}");
    }

    private static string ProbeLiveDesktopCapture(string stagesDir)
    {
        try
        {
            using var dxgi = new DxgiCaptureBackend();
            CapturedFrame? captured = null;
            for (int i = 0; i < 5 && captured is null; i++) captured = dxgi.Capture(80);
            if (captured is not null)
            {
                byte[] pixels = dxgi.ReadPixels(captured);
                SaveBgraPng(Path.Combine(stagesDir, "00_live_dxgi_desktop_capture.png"), pixels, captured.Width, captured.Height);
                return $"DXGI_LIVE_CAPTURED ({captured.Width}x{captured.Height})";
            }
            return "DXGI_OPENED_NO_INITIAL_FRAME";
        }
        catch (Exception dxgiError)
        {
            try
            {
                using var gdi = new GdiCaptureBackend();
                if (gdi.Capture() is { Bgra: { } gdiPixels } gdiFrame)
                {
                    SaveBgraPng(Path.Combine(stagesDir, "00_live_gdi_thread_desktop.png"), gdiPixels, gdiFrame.Width, gdiFrame.Height);
                    return $"DXGI_BLOCKED ({dxgiError.GetType().Name} 0x{dxgiError.HResult:X8}: {dxgiError.Message}); GDI_THREAD_DESKTOP_CAPTURED ({gdiFrame.Width}x{gdiFrame.Height})";
                }
            }
            catch { }
            return $"DXGI_BLOCKED ({dxgiError.GetType().Name} 0x{dxgiError.HResult:X8}: {dxgiError.Message})";
        }
    }

    private static (byte[] DecodedBgra, byte[] Rendered1To1, byte[] RenderedFit) RunStage3And4Capture(byte[] srcBgra, int w, int h, int bitrate)
    {
        using var encoder = new H264Encoder(null, w, h, hardware: true, fps: 30, bitrate: bitrate);
        using var gpuDecoder = new H264Decoder(w, h, hardware: true);
        using var cpuReadDecoder = new H264Decoder(w, h, hardware: true);

        byte[]? decodedBgra = null;
        GpuVideoFrame? lastSurface = null;
        try
        {
            for (int i = 0; i < 6; i++)
            {
                if (encoder.EncodeBgra(srcBgra, i * 333333L, i == 0) is not { } pkt) continue;
                if (cpuReadDecoder.Decode(pkt.Data, pkt.Timestamp) is { } px) decodedBgra = px;
                if (gpuDecoder.DecodeGpu(pkt.Data, pkt.Timestamp) is { } surf)
                {
                    lastSurface?.Dispose();
                    lastSurface = surf;
                }
            }
            if (decodedBgra is null || lastSurface is null)
                throw new InvalidOperationException("Failed to decode hardware H.264 frame for stage export");

            byte[] rendered1To1 = RenderWithNativeD3D11(lastSurface, w, h, new ViewportOptions(100, 0, 0), out _);
            byte[] renderedFit = RenderWithNativeD3D11(lastSurface, 1536, 864, new ViewportOptions(0, 0.5, 0.5), out _);
            return (decodedBgra, rendered1To1, renderedFit);
        }
        finally { lastSurface?.Dispose(); }
    }
}
