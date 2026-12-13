using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Viewer.Rendering;

internal static partial class OfficeTextQuality
{
    private static CodecPathSample MeasureDeflateBgra(byte[] srcBgra, int w, int h, int dpi)
    {
        var encSw = Stopwatch.StartNew();
        using var ms = new MemoryStream();
        using (var zip = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(srcBgra);
        encSw.Stop();
        byte[] compressed = ms.ToArray();

        var decSw = Stopwatch.StartNew();
        byte[] decoded = new byte[srcBgra.Length];
        ms.Position = 0;
        using (var unzip = new DeflateStream(ms, CompressionMode.Decompress))
            unzip.ReadExactly(decoded);
        decSw.Stop();

        if (!srcBgra.AsSpan().SequenceEqual(decoded)) throw new InvalidDataException("RGB lossless pixels changed");
        return new("DeflateBgra (Lossless)", $"{w}x{h}", dpi, 0, 1, compressed.Length,
            encSw.Elapsed.TotalMilliseconds, decSw.Elapsed.TotalMilliseconds, (ulong)srcBgra.Length,
            EvaluateMetrics(srcBgra, decoded, w, h));
    }

    private static CodecPathSample MeasureH264GpuRenderPath(byte[] srcBgra, int w, int h, int dpi, int bitrate, string? customLabel = null)
    {
        using var encoder = new H264Encoder(null, w, h, hardware: true, fps: 30, bitrate: bitrate);
        using var decoder = new H264Decoder(w, h, hardware: true);
        long totalBytes = 0;
        int frames = 0;
        var encTimes = new List<double>();
        GpuVideoFrame? lastSurface = null;
        try
        {
            for (int i = 0; i < 8; i++)
            {
                var sw = Stopwatch.StartNew();
                if (encoder.EncodeBgra(srcBgra, i * 333333L, i == 0) is not { } pkt) continue;
                encTimes.Add(sw.Elapsed.TotalMilliseconds);
                totalBytes += pkt.Data.Length;
                if (decoder.DecodeGpu(pkt.Data, pkt.Timestamp) is { } surf)
                {
                    lastSurface?.Dispose();
                    lastSurface = surf;
                    frames++;
                }
            }
            if (lastSurface is null) throw new InvalidOperationException("No GPU decoded frame");
            ulong decodeReadback = decoder.Timing.ReadbackBytes;
            byte[] rendered = RenderWithNativeD3D11(lastSurface, w, h, new ViewportOptions(100, 0, 0), out double steadyDrawMs);
            string label = customLabel ?? $"HW H.264 -> GPU D3D11 Render ({bitrate / 1_000_000}Mbps)";
            return new(label, $"{w}x{h}", dpi, bitrate, frames, totalBytes,
                encTimes.Average(), decoder.Timing.TotalMs + steadyDrawMs, decodeReadback,
                EvaluateMetrics(srcBgra, rendered, w, h));
        }
        finally { lastSurface?.Dispose(); }
    }

    private static CodecPathSample MeasureH264CpuDecodePath(byte[] srcBgra, int w, int h, int dpi, bool hardwareEncode, bool hardwareDecode, int bitrate)
    {
        using var encoder = new H264Encoder(null, w, h, hardware: hardwareEncode, fps: 30, bitrate: bitrate);
        using var decoder = new H264Decoder(w, h, hardware: hardwareDecode);
        long totalBytes = 0;
        int frames = 0;
        byte[]? lastBgra = null;
        var encTimes = new List<double>();
        var decTimes = new List<double>();
        for (int i = 0; i < 8; i++)
        {
            var sw = Stopwatch.StartNew();
            if (encoder.EncodeBgra(srcBgra, i * 333333L, i == 0) is not { } pkt) continue;
            encTimes.Add(sw.Elapsed.TotalMilliseconds);
            totalBytes += pkt.Data.Length;
            sw.Restart();
            if (decoder.Decode(pkt.Data, pkt.Timestamp) is { } px)
            {
                decTimes.Add(sw.Elapsed.TotalMilliseconds);
                lastBgra = px;
                frames++;
            }
        }
        if (lastBgra is null) throw new InvalidOperationException("No CPU decoded frame");
        string name = hardwareEncode
            ? $"HW H.264 -> WPF Readback ({bitrate / 1_000_000}Mbps)"
            : $"SW H.264 -> CPU Bilateral ({bitrate / 1_000_000}Mbps)";
        return new(name, $"{w}x{h}", dpi, bitrate, frames, totalBytes,
            encTimes.Average(), decTimes.Average(), decoder.Timing.ReadbackBytes,
            EvaluateMetrics(srcBgra, lastBgra, w, h));
    }

    private static CodecPathSample MeasureHybridRegionPatchOn1080p(byte[] srcBgra, int w, int h, int dpi)
    {
        // Base H.264 frame at 8 Mbps + lossless RDR1 compensation over active editor/text dirty region (~12% screen area)
        using var encoder = new H264Encoder(null, w, h, hardware: true, fps: 30, bitrate: 8_000_000);
        using var decoder = new H264Decoder(w, h, hardware: true);
        byte[]? baseDecoded = null;
        long h264Bytes = 0;
        for (int i = 0; i < 4; i++)
        {
            if (encoder.EncodeBgra(srcBgra, i * 333333L, i == 0) is not { } pkt) continue;
            h264Bytes = pkt.Data.Length;
            if (decoder.Decode(pkt.Data, pkt.Timestamp) is { } px) baseDecoded = px;
        }
        if (baseDecoded is null) throw new InvalidOperationException("Hybrid base frame missing");
        var sw = Stopwatch.StartNew();
        RegionRect[] rawDirty = [new(12, 8, 920, 260)];
        var tiles = RegionCompensationProtocol.PlanTiles(rawDirty, w, h, RegionCompensationProtocol.DefaultTileSize);
        var patches = tiles.Select(t => RegionCompensationProtocol.CreatePatch(srcBgra, w, h, t)).ToArray();
        var compPkt = new RegionCompensationPacket(1, 1, 4, 1, w, h, [], patches);
        byte[] wireComp = RegionCompensationProtocol.Encode(compPkt);
        double encodePatchMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        var receiver = new RegionCompensationProtocol.ReceiverState(() => { }, enabled: true);
        receiver.OnVideoFrameDecoded(4, 1, 1, w, h);
        byte[] hybridSurface = (byte[])baseDecoded.Clone();
        if (receiver.TryApply(RegionCompensationProtocol.Decode(wireComp), hybridSurface) != RegionApplyOutcome.Applied)
            throw new InvalidOperationException("Hybrid RDR1 patch apply failed");
        double applyMs = sw.Elapsed.TotalMilliseconds;

        ulong patchReadbackBytes = (ulong)patches.Sum(static p => (long)p.UncompressedBytes);
        return new("Hybrid H.264 + RDR1 Lossless Dirty Tile (Stage B)", $"{w}x{h}", dpi, 8_000_000, 1,
            h264Bytes + wireComp.Length, encodePatchMs, applyMs, patchReadbackBytes,
            EvaluateMetrics(srcBgra, hybridSurface, w, h));
    }

    private static (TextQualityMetrics Settle0, TextQualityMetrics Settle6, int TransBytes, int SettleBytes, byte[] Settle0Bgra, byte[] Settle6Bgra)
        MeasureStaticSettleTransition(byte[] targetBgra, int w, int h, int bitrate)
    {
        // Simulate switching from an active dark application workspace with UI chrome/cards to a full-screen ClearType document/spreadsheet.
        byte[] prevBgra = new byte[targetBgra.Length];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bool card = (x % 320 < 280) && (y % 180 < 140);
                prevBgra[i + 0] = (byte)(card ? 48 + ((x * 7 + y * 3) & 31) : 28);
                prevBgra[i + 1] = (byte)(card ? 40 + ((x * 5 + y * 11) & 31) : 24);
                prevBgra[i + 2] = (byte)(card ? 36 + ((x * 3 + y * 7) & 31) : 22);
                prevBgra[i + 3] = 255;
            }
        }

        (byte[] Img, int TransLen, int ExtraLen) RunSequence(int settleFrames)
        {
            using var encoder = new H264Encoder(null, w, h, hardware: true, fps: 30, bitrate: bitrate);
            using var decoder = new H264Decoder(w, h, hardware: true);
            byte[]? last = null;
            int trans = 0, extra = 0;
            for (int f = 0; f < 4 + settleFrames; f++)
            {
                byte[] src = f < 3 ? prevBgra : targetBgra;
                if (encoder.EncodeBgra(src, f * 333333L, f == 0) is not { } pkt) continue;
                if (f == 3) trans = pkt.Data.Length;
                else if (f > 3) extra += pkt.Data.Length;
                if (decoder.Decode(pkt.Data, pkt.Timestamp) is { } px) last = px;
            }
            return (last ?? throw new InvalidOperationException("Settle sequence failed"), trans, extra);
        }

        var s0 = RunSequence(0);
        var s6 = RunSequence(6);
        return (EvaluateMetrics(targetBgra, s0.Img, w, h), EvaluateMetrics(targetBgra, s6.Img, w, h), s6.TransLen, s6.ExtraLen, s0.Img, s6.Img);
    }

    private static List<ViewportScaleSample> MeasureViewportScalingMatrix(byte[] srcBgra, int w, int h)
    {
        var list = new List<ViewportScaleSample>();
        using var encoder = new H264Encoder(null, w, h, hardware: true, fps: 30, bitrate: 12_000_000);
        using var decoder = new H264Decoder(w, h, hardware: true);
        GpuVideoFrame? surface = null;
        try
        {
            for (int i = 0; i < 6; i++)
            {
                if (encoder.EncodeBgra(srcBgra, i * 333333L, i == 0) is not { } pkt) continue;
                if (decoder.DecodeGpu(pkt.Data, pkt.Timestamp) is { } s) { surface?.Dispose(); surface = s; }
            }
            if (surface is null) throw new InvalidOperationException("Viewport scaling decode failed");

            (string Label, int Zoom, int Cw, int Ch)[] cases =
            [
                ("D3D11 Exact 1:1 (Zoom=100)", 100, 1920, 1080),
                ("D3D11 Fit Downscale 80% (Zoom=0, 1536x864)", 0, 1536, 864),
                ("D3D11 Upscale 125% Crop (Zoom=125)", 125, 1600, 900),
                ("D3D11 Upscale 150% Crop (Zoom=150)", 150, 1600, 900),
                ("D3D11 Upscale 200% Crop (Zoom=200)", 200, 1600, 900)
            ];

            foreach (var c in cases)
            {
                var opts = new ViewportOptions(c.Zoom, 0, 0);
                byte[] rendered = RenderWithNativeD3D11(surface, c.Cw, c.Ch, opts, out double steadyDrawMs);
                byte[] expectedView = BuildReferenceViewport(srcBgra, w, h, c.Cw, c.Ch, opts);
                list.Add(new(c.Label, c.Zoom, w, h, c.Cw, c.Ch, steadyDrawMs,
                    EvaluateMetrics(expectedView, rendered, c.Cw, c.Ch)));
            }
            return list;
        }
        finally { surface?.Dispose(); }
    }

    private static byte[] RenderWithNativeD3D11(GpuVideoFrame surface, int clientWidth, int clientHeight, ViewportOptions viewport, out double steadyDrawMs)
    {
        nint parent = CreateTestHostWindow(clientWidth + 32, clientHeight + 64);
        nint child = 0;
        try
        {
            child = GraphicsDiagnostics.CreateChildWindow(parent);
            if (!MoveWindow(child, 0, 0, clientWidth, clientHeight, true))
                throw new InvalidOperationException("MoveWindow child failed");
            PumpPendingMessages();
            using var renderer = new D3D11Renderer(surface, child);
            return renderer.DrawAndReadBackbufferForTest(surface, clientWidth, clientHeight, viewport, out steadyDrawMs);
        }
        finally
        {
            if (child != 0) GraphicsDiagnostics.DestroyChildWindow(child);
            if (parent != 0) DestroyWindow(parent);
        }
    }

    private static byte[] BuildReferenceViewport(byte[] srcBgra, int srcW, int srcH, int clientW, int clientH, ViewportOptions opts)
    {
        var layout = VideoViewport.Calculate(clientW, clientH, srcW, srcH, opts);
        if (layout.SourceWidth == layout.DestinationWidth && layout.SourceHeight == layout.DestinationHeight &&
            layout.DestinationX == 0 && layout.DestinationY == 0 && layout.DestinationWidth == clientW && layout.DestinationHeight == clientH)
        {
            byte[] crop = new byte[clientW * clientH * 4];
            for (int y = 0; y < clientH; y++)
            {
                int srcOff = ((layout.SourceY + y) * srcW + layout.SourceX) * 4;
                Buffer.BlockCopy(srcBgra, srcOff, crop, y * clientW * 4, clientW * 4);
            }
            return crop;
        }
        byte[] dst = new byte[clientW * clientH * 4];
        double scaleX = (double)layout.SourceWidth / layout.DestinationWidth;
        double scaleY = (double)layout.SourceHeight / layout.DestinationHeight;
        for (int dy = 0; dy < clientH; dy++)
        {
            for (int dx = 0; dx < clientW; dx++)
            {
                int di = (dy * clientW + dx) * 4;
                dst[di + 3] = 255;
                if (dx < layout.DestinationX || dy < layout.DestinationY ||
                    dx >= layout.DestinationX + layout.DestinationWidth || dy >= layout.DestinationY + layout.DestinationHeight)
                    continue;
                double sx = layout.SourceX + (dx - layout.DestinationX + 0.5) * scaleX - 0.5;
                double sy = layout.SourceY + (dy - layout.DestinationY + 0.5) * scaleY - 0.5;
                int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
                double fx = sx - x0, fy = sy - y0;
                int x0c = Math.Clamp(x0, 0, srcW - 1), x1c = Math.Clamp(x0 + 1, 0, srcW - 1);
                int y0c = Math.Clamp(y0, 0, srcH - 1), y1c = Math.Clamp(y0 + 1, 0, srcH - 1);
                int r00 = (y0c * srcW + x0c) * 4, r10 = (y0c * srcW + x1c) * 4;
                int r01 = (y1c * srcW + x0c) * 4, r11 = (y1c * srcW + x1c) * 4;
                double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
                for (int c = 0; c < 3; c++)
                {
                    double val = srcBgra[r00 + c] * w00 + srcBgra[r10 + c] * w10 + srcBgra[r01 + c] * w01 + srcBgra[r11 + c] * w11;
                    dst[di + c] = (byte)Math.Clamp((int)Math.Round(val), 0, 255);
                }
            }
        }
        return dst;
    }

    public static TextQualityMetrics EvaluateMetrics(byte[] reference, byte[] test, int width, int height)
    {
        int pixelCount = width * height;
        // Precompute reference BT.709 luma once so the 3x5 neighborhood scan does not repeat per-pixel multiplications up to 15x.
        double[] refLuma = new double[pixelCount];
        for (int p = 0; p < pixelCount; p++)
        {
            int i = p * 4;
            refLuma[p] = 0.2126 * reference[i + 2] + 0.7152 * reference[i + 1] + 0.0722 * reference[i];
        }

        double sumY = 0, sumY2 = 0, sumChroma = 0;
        double sumNeutralBleed = 0, sumDarkSat = 0, sumSyntaxErr = 0;
        double refGrad = 0, tstGrad = 0;
        int neutralNearText = 0, bleedOutliers = 0, darkCores = 0, syntaxCount = 0;
        long legacyEdgeErr = 0, legacyColorErr = 0;
        int legacyEdges = 0, legacyColored = 0;

        for (int y = 0; y < height; y++)
        {
            int rowStart = y * width;
            int nyMin = Math.Max(0, y - 1), nyMax = Math.Min(height - 1, y + 1);
            double prevY1 = 0;
            for (int x = 0; x < width; x++)
            {
                int p = rowStart + x;
                int i = p * 4;
                int b0 = reference[i], g0 = reference[i + 1], r0 = reference[i + 2];
                int b1 = test[i], g1 = test[i + 1], r1 = test[i + 2];

                double y0 = refLuma[p];
                double y1 = 0.2126 * r1 + 0.7152 * g1 + 0.0722 * b1;
                double dy = y1 - y0;
                sumY += Math.Abs(dy);
                sumY2 += dy * dy;

                double cb0 = (b0 - y0) / 1.8556, cr0 = (r0 - y0) / 1.5748;
                double cb1 = (b1 - y1) / 1.8556, cr1 = (r1 - y1) / 1.5748;
                sumChroma += Math.Sqrt((cb1 - cb0) * (cb1 - cb0) + (cr1 - cr0) * (cr1 - cr0));

                int sat0 = Math.Max(r0, Math.Max(g0, b0)) - Math.Min(r0, Math.Min(g0, b0));
                if (sat0 <= 8)
                {
                    bool nearEdge = false;
                    int nxMin = Math.Max(0, x - 2), nxMax = Math.Min(width - 1, x + 2);
                    for (int ny = nyMin; ny <= nyMax && !nearEdge; ny++)
                    {
                        int nRow = ny * width;
                        for (int nx = nxMin; nx <= nxMax; nx++)
                        {
                            if (Math.Abs(refLuma[nRow + nx] - y0) > 25.0) { nearEdge = true; break; }
                        }
                    }
                    if (nearEdge)
                    {
                        int sat1 = Math.Max(r1, Math.Max(g1, b1)) - Math.Min(r1, Math.Min(g1, b1));
                        neutralNearText++;
                        int excess = Math.Max(0, sat1 - sat0);
                        sumNeutralBleed += excess;
                        if (excess > 15) bleedOutliers++;
                        if (y0 < 80.0) { darkCores++; sumDarkSat += excess; }
                    }
                }

                if (x > 0 && x + 1 < width && sat0 >= 35)
                {
                    int il = i - 4, ir = i + 4;
                    int drL = reference[il + 2] - reference[il], drC = r0 - b0, drR = reference[ir + 2] - reference[ir];
                    if ((drC > 25 && (drL > 15 || drR > 15)) || (drC < -25 && (drL < -15 || drR < -15)))
                    {
                        syntaxCount++;
                        sumSyntaxErr += (Math.Abs(r1 - r0) + Math.Abs(g1 - g0) + Math.Abs(b1 - b0)) / 3.0;
                    }
                }

                if (x > 0)
                {
                    double py0 = refLuma[p - 1];
                    if (Math.Abs(y0 - py0) >= 20.0)
                    {
                        refGrad += Math.Abs(y0 - py0);
                        tstGrad += Math.Abs(y1 - prevY1);
                    }

                    int ip = i - 4;
                    int legRef = ((19 * b0 + 183 * g0 + 54 * r0) >> 8) - ((19 * reference[ip] + 183 * reference[ip + 1] + 54 * reference[ip + 2]) >> 8);
                    if (Math.Abs(legRef) >= 20)
                    {
                        int legOut = ((19 * b1 + 183 * g1 + 54 * r1) >> 8) - ((19 * test[ip] + 183 * test[ip + 1] + 54 * test[ip + 2]) >> 8);
                        legacyEdgeErr += Math.Abs(legRef - legOut);
                        legacyEdges++;
                    }
                    if (b0 - r0 >= 20)
                    {
                        legacyColorErr += Math.Abs(b0 - b1) + Math.Abs(g0 - g1) + Math.Abs(r0 - r1);
                        legacyColored++;
                    }
                }
                prevY1 = y1;
            }
        }

        double n = pixelCount;
        double mse = sumY2 / n;
        double psnr = mse <= 1e-9 ? 99.0 : 10.0 * Math.Log10((255.0 * 255.0) / mse);
        return new(
            Math.Round(sumY / n, 3),
            Math.Round(psnr, 2),
            Math.Round(sumChroma / n, 3),
            Math.Round(neutralNearText > 0 ? sumNeutralBleed / neutralNearText : 0, 3),
            bleedOutliers,
            Math.Round(darkCores > 0 ? sumDarkSat / darkCores : 0, 3),
            Math.Round(syntaxCount > 0 ? sumSyntaxErr / syntaxCount : 0, 3),
            Math.Round(refGrad > 0 ? tstGrad / refGrad : 1.0, 4),
            legacyEdges,
            Math.Round(legacyEdges > 0 ? (double)legacyEdgeErr / legacyEdges : 0, 3),
            legacyColored,
            Math.Round(legacyColored > 0 ? (double)legacyColorErr / (3.0 * legacyColored) : 0, 3));
    }
}
