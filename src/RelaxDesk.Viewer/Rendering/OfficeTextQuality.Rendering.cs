using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RelaxDesk.Viewer.Rendering;

internal static partial class OfficeTextQuality
{
    private static byte[] RenderReference()
    {
        var bitmap = RenderReferenceBitmap();
        var pixels = new byte[Width * Height * 4];
        bitmap.CopyPixels(pixels, Width * 4, 0);
        return pixels;
    }

    internal static BitmapSource RenderReferenceBitmap()
    {
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(Brushes.WhiteSmoke, null, new System.Windows.Rect(0, 0, Width, Height));
            var font = new Typeface("Consolas");
            for (int row = 0; row < 24; row++)
            {
                double size = 11 + 2 * (row % 3);
                double y = 20 + 27 * row;
                var prefix = new FormattedText($"{row + 1:D2}   static string Message({row}) => ", CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, font, size, Brushes.Black, 1);
                var suffix = new FormattedText("\"中文 日本語 editor_0123456789\";", CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, font, size, Brushes.DarkBlue, 1);
                for (int column = 0; column < 3; column++)
                {
                    double x = 20 + 410 * column;
                    context.DrawText(prefix, new Point(x, y));
                    context.DrawText(suffix, new Point(x + prefix.WidthIncludingTrailingWhitespace, y));
                }
            }
        }
        var bitmap = new RenderTargetBitmap(Width, Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] RenderWpfDirectWriteDesktop(int w, int h, int dpi)
    {
        double scale = dpi / 96.0;
        double dipW = w / scale, dipH = h / scale;
        var drawing = new DrawingVisual();
        using (var ctx = drawing.RenderOpen())
        {
            ctx.DrawRectangle(Brushes.White, null, new System.Windows.Rect(0, 0, dipW, dipH / 2));
            ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(30, 30, 30)), null, new System.Windows.Rect(0, dipH / 2, dipW, dipH / 2));
            var yahei = new Typeface("Microsoft YaHei UI");
            var consolas = new Typeface("Consolas");
            double y = 10;
            int[] sizes = [10, 12, 14, 16, 20];
            for (int r = 0; y + 24 < dipH / 2; r++)
            {
                double sz = sizes[r % sizes.Length];
                var ft = new FormattedText(
                    $"[{sz}px DPI={dpi}] 远程桌面清晰度测试：细小笔画（赢、馨、鬱、囊、龜）与 0123456789 边缘保真",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, yahei, sz,
                    r % 4 == 3 ? Brushes.DarkBlue : Brushes.Black, scale);
                ctx.DrawText(ft, new Point(14, y));
                y += sz + 6;
            }
            y = dipH / 2 + 10;
            for (int r = 0; y + 20 < dipH; r++)
            {
                var c1 = new FormattedText($"public static DecodedSurface? DecodeGpu_{r:D2}(ReadOnlySpan<byte> nal) ",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, consolas, 13,
                    new SolidColorBrush(Color.FromRgb(86, 156, 214)), scale);
                var c2 = new FormattedText("// 零拷贝双边色度重建与 1:1 像素对齐",
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, yahei, 12,
                    new SolidColorBrush(Color.FromRgb(106, 153, 85)), scale);
                ctx.DrawText(c1, new Point(16, y));
                ctx.DrawText(c2, new Point(16 + c1.WidthIncludingTrailingWhitespace, y));
                y += 19;
            }
        }
        var rtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(drawing);
        byte[] bgra = new byte[w * h * 4];
        rtb.CopyPixels(bgra, w * 4, 0);
        for (int i = 0; i < w * h; i++) bgra[i * 4 + 3] = 255;
        return bgra;
    }

    private static byte[] RenderWin32ClearTypeDesktop(int w, int h, int dpi)
    {
        double s = dpi / 96.0;
        int Scale(int px) => Math.Max(8, (int)Math.Round(px * s));

        var bmi = new Bitmapinfoheader
        {
            biSize = (uint)Marshal.SizeOf<Bitmapinfoheader>(),
            biWidth = w,
            biHeight = -h,
            biPlanes = 1,
            biBitCount = 32
        };
        nint dc = CreateCompatibleDC(0);
        nint dib = CreateDIBSection(dc, ref bmi, 0, out nint bits, 0, 0);
        nint oldBmp = SelectObject(dc, dib);
        try
        {
            void Fill(int l, int t, int r, int b, uint colorRef)
            {
                var rc = new Rect { Left = l, Top = t, Right = r, Bottom = b };
                nint br = CreateSolidBrush(colorRef);
                FillRect(dc, ref rc, br);
                DeleteObject(br);
            }

            Fill(0, 0, w / 2, h / 2, Rgb(255, 255, 255));
            Fill(w / 2, 0, w, h / 2, Rgb(248, 250, 252));
            Fill(0, h / 2, w, h, Rgb(30, 30, 30));

            nint pen = CreatePen(0, 1, Rgb(203, 213, 225));
            nint oldPen = SelectObject(dc, pen);
            for (int gy = Scale(28); gy < h / 2; gy += Scale(24)) { MoveToEx(dc, w / 2, gy, 0); LineTo(dc, w, gy); }
            for (int gx = w / 2; gx < w; gx += Scale(120)) { MoveToEx(dc, gx, 0, 0); LineTo(dc, gx, h / 2); }
            SelectObject(dc, oldPen);
            DeleteObject(pen);

            SetBkMode(dc, 1);
            int[] sizes = [10, 12, 14, 16, 20];
            nint[] yaheiFonts = sizes.Select(sz => CreateClearTypeFont(-Scale(sz), "Microsoft YaHei UI")).ToArray();
            nint f12 = yaheiFonts[1];
            nint fCode = CreateClearTypeFont(-Scale(13), "Consolas");

            string[] webLines =
            [
                "远程桌面文字清晰度测试：细小笔画（如“赢、馨、鬱、囊、龜、龘”）与数字 0123456789 边缘锐利度。",
                "当使用 NV12 4:2:0 色度降采样传输 ClearType 文本时，红蓝子像素偶极子易与 2x2 色度块串色。",
                "办公文档摘要：第一季度营收增长 18.45%，研发投入占比 24.70%，累计处理工单 98,765 件。",
                "API 响应延迟 P50 = 0.91ms, P95 = 1.41ms | HTTP/2 200 OK | Content-Type: application/json"
            ];

            int y = Scale(8);
            for (int row = 0; y + Scale(22) < h / 2; row++)
            {
                int szIdx = row % sizes.Length;
                SelectObject(dc, yaheiFonts[szIdx]);
                SetTextColor(dc, row % 5 == 4 ? Rgb(29, 78, 216) : Rgb(15, 23, 42));
                string txt = webLines[row % webLines.Length];
                TextOutW(dc, Scale(14), y, txt, txt.Length);
                y += Scale(sizes[szIdx] + 6);
            }

            SelectObject(dc, f12);
            for (int r = 0; Scale(8) + r * Scale(24) < h / 2 - Scale(16); r++)
            {
                for (int c = 0; w / 2 + Scale(8) + c * Scale(120) < w - Scale(90); c++)
                {
                    string cell;
                    if (r == 0)
                    {
                        SetTextColor(dc, Rgb(30, 41, 59));
                        cell = $"指标列_{c + 1:D2}";
                    }
                    else if ((r + c) % 6 == 0)
                    {
                        SetTextColor(dc, Rgb(185, 28, 28));
                        cell = $"-¥{(r * 13 + c) % 99},{(r * 317 + c * 41) % 1000:D3}.{(r * 19 + c) % 100:D2}";
                    }
                    else
                    {
                        SetTextColor(dc, Rgb(15, 23, 42));
                        cell = $"¥{(r * 29 + c) % 999},{(r * 613 + c * 83) % 1000:D3}.{(r * 37 + c) % 100:D2}";
                    }
                    TextOutW(dc, w / 2 + Scale(8) + c * Scale(120), Scale(6) + r * Scale(24), cell, cell.Length);
                }
            }

            y = h / 2 + Scale(10);
            for (int row = 0; y + Scale(18) < h; row++)
            {
                string ln = $"{row + 1,4}";
                SelectObject(dc, fCode);
                SetTextColor(dc, Rgb(133, 133, 133));
                TextOutW(dc, Scale(10), y, ln, ln.Length);
                for (int col = 0; col < 2; col++)
                {
                    int bx = Scale(64) + col * (w / 2 - Scale(40));
                    if (bx + Scale(420) > w) break;
                    SelectObject(dc, fCode);
                    SetTextColor(dc, Rgb(86, 156, 214)); TextOutW(dc, bx, y, "public static", 13);
                    SetTextColor(dc, Rgb(78, 201, 176)); TextOutW(dc, bx + Scale(104), y, "DecodedSurface?", 15);
                    SetTextColor(dc, Rgb(220, 220, 170)); TextOutW(dc, bx + Scale(224), y, "DecodeGpu", 9);
                    SetTextColor(dc, Rgb(212, 212, 212)); TextOutW(dc, bx + Scale(296), y, "(ReadOnlySpan<byte> nal)", 24);
                    if (bx + Scale(640) <= w)
                    {
                        SelectObject(dc, f12);
                        const string cmt = "// 零拷贝硬件解码与双边色度重建";
                        SetTextColor(dc, Rgb(106, 153, 85)); TextOutW(dc, bx + Scale(488), y, cmt, cmt.Length);
                    }
                }
                y += Scale(19);
            }

            foreach (nint hf in yaheiFonts) DeleteObject(hf);
            DeleteObject(fCode);
            GdiFlush();

            byte[] outBgra = new byte[w * h * 4];
            Marshal.Copy(bits, outBgra, 0, outBgra.Length);
            for (int i = 0; i < w * h; i++) outBgra[i * 4 + 3] = 255;
            return outBgra;
        }
        finally
        {
            SelectObject(dc, oldBmp);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    private static void SaveBgraPng(string path, byte[] bgra, int width, int height)
    {
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static void SaveNv12PlaneSheetPng(string path, byte[] nv12, int width, int height)
    {
        // Left half: full-res Y luma; Right half: 2x nearest-expanded false-color Cb/Cr visualization
        byte[] vis = new byte[width * height * 4];
        int uvBase = width * height;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                if (x < width / 2)
                {
                    byte lum = nv12[y * width + x];
                    vis[o] = lum; vis[o + 1] = lum; vis[o + 2] = lum; vis[o + 3] = 255;
                }
                else
                {
                    int sx = x - width / 2;
                    byte u = nv12[uvBase + (y / 2) * width + (sx & ~1)];
                    byte v = nv12[uvBase + (y / 2) * width + (sx & ~1) + 1];
                    vis[o] = u; vis[o + 1] = 128; vis[o + 2] = v; vis[o + 3] = 255;
                }
            }
        }
        SaveBgraPng(path, vis, width, height);
    }

    private static void SaveZoomedComparisonStripPng(string path, int srcW, int srcH, Int32Rect roi, int zoomFactor, params (string Label, byte[] Pixels)[] panels)
    {
        int headerH = 34;
        int pad = 12;
        int panelW = roi.Width * zoomFactor;
        int panelH = roi.Height * zoomFactor;
        int totalW = pad + panels.Length * (panelW + pad);
        int totalH = headerH + panelH + pad;

        var dv = new DrawingVisual();
        using (var ctx = dv.RenderOpen())
        {
            ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(15, 23, 42)), null, new System.Windows.Rect(0, 0, totalW, totalH));
            var tf = new Typeface("Segoe UI Semibold");

            for (int p = 0; p < panels.Length; p++)
            {
                int ox = pad + p * (panelW + pad);
                int oy = headerH;
                byte[] zoomed = new byte[panelW * panelH * 4];
                byte[] src = panels[p].Pixels;
                for (int ry = 0; ry < roi.Height; ry++)
                {
                    for (int rx = 0; rx < roi.Width; rx++)
                    {
                        int si = ((roi.Y + ry) * srcW + (roi.X + rx)) * 4;
                        byte b = src[si], g = src[si + 1], r = src[si + 2];
                        for (int zy = 0; zy < zoomFactor; zy++)
                        {
                            for (int zx = 0; zx < zoomFactor; zx++)
                            {
                                int di = ((ry * zoomFactor + zy) * panelW + (rx * zoomFactor + zx)) * 4;
                                bool grid = zx == zoomFactor - 1 || zy == zoomFactor - 1;
                                zoomed[di + 0] = grid ? (byte)((b * 7 + 128) / 8) : b;
                                zoomed[di + 1] = grid ? (byte)((g * 7 + 128) / 8) : g;
                                zoomed[di + 2] = grid ? (byte)((r * 7 + 128) / 8) : r;
                                zoomed[di + 3] = 255;
                            }
                        }
                    }
                }

                var bmp = BitmapSource.Create(panelW, panelH, 96, 96, PixelFormats.Bgra32, null, zoomed, panelW * 4);
                ctx.DrawImage(bmp, new System.Windows.Rect(ox, oy, panelW, panelH));
                var label = new FormattedText(panels[p].Label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    tf, 14, Brushes.White, 1.0);
                ctx.DrawText(label, new Point(ox + 4, 8));
            }
        }

        var rtb = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        png.Save(fs);
    }

    private static string BuildMarkdownReport(
        string liveCaptureStatus,
        string codecCapsJson,
        TextQualityMetrics legacyGpuColor,
        TextQualityMetrics optGpuColor,
        TextQualityMetrics legacyCpuColor,
        TextQualityMetrics optCpuColor,
        TextQualityMetrics settle0,
        TextQualityMetrics settle3,
        int transBytes,
        int settleBytes,
        List<CodecPathSample> codecMatrix,
        List<ViewportScaleSample> viewportMatrix)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# RelaxDesk 桌面文字画质量化测试报告");
        sb.AppendLine();
        sb.AppendLine($"- **实时桌面采集状态**：`{liveCaptureStatus}`");
        sb.AppendLine($"- **硬件编解码与 4:4:4 实测能力 JSON**：`{codecCapsJson}`");
        sb.AppendLine();
        sb.AppendLine("## 1. Stage 2 色彩转换与色度重建优化前后对比 (1920x1080 真实 ClearType)");
        sb.AppendLine();
        sb.AppendLine("| 路径 | Luma PSNR (dB) | 中性字异常彩边均值 | 彩边异常像素数 (>15) | 黑字核伪饱和度 | 彩色语法字误差 | 边缘锐度保持率 |");
        sb.AppendLine("| :--- | ---: | ---: | ---: | ---: | ---: | ---: |");
        sb.AppendLine($"| 旧版 GPU `VideoProcessorBlt` | {legacyGpuColor.LumaPsnrDb:F2} | {legacyGpuColor.NeutralBleedMean:F2} | {legacyGpuColor.NeutralBleedOutliers:N0} | {legacyGpuColor.DarkCoreSatMean:F2} | {legacyGpuColor.ColoredSyntaxErr:F2} | {legacyGpuColor.EdgeSharpnessRatio:F4} |");
        sb.AppendLine($"| **新版 GPU HLSL 相干度+双边重建** | **{optGpuColor.LumaPsnrDb:F2}** | **{optGpuColor.NeutralBleedMean:F2}** | **{optGpuColor.NeutralBleedOutliers:N0}** | **{optGpuColor.DarkCoreSatMean:F2}** | **{optGpuColor.ColoredSyntaxErr:F2}** | **{optGpuColor.EdgeSharpnessRatio:F4}** |");
        sb.AppendLine($"| 旧版 CPU 2x2 Box + 最近邻 | {legacyCpuColor.LumaPsnrDb:F2} | {legacyCpuColor.NeutralBleedMean:F2} | {legacyCpuColor.NeutralBleedOutliers:N0} | {legacyCpuColor.DarkCoreSatMean:F2} | {legacyCpuColor.ColoredSyntaxErr:F2} | {legacyCpuColor.EdgeSharpnessRatio:F4} |");
        sb.AppendLine($"| **新版 CPU 相干度+双边重建** | **{optCpuColor.LumaPsnrDb:F2}** | **{optCpuColor.NeutralBleedMean:F2}** | **{optCpuColor.NeutralBleedOutliers:N0}** | **{optCpuColor.DarkCoreSatMean:F2}** | **{optCpuColor.ColoredSyntaxErr:F2}** | **{optCpuColor.EdgeSharpnessRatio:F4}** |");
        sb.AppendLine();
        sb.AppendLine("## 2. 编码器、分辨率、DPI 与码率矩阵");
        sb.AppendLine();
        sb.AppendLine("| 媒体路径 / 场景 | 分辨率@DPI | 总编码字节 | 编码耗时(ms) | 解码/渲染(ms) | CPU Readback(B) | Luma PSNR(dB) | 彩边均值 | 彩边异常点 | 边缘锐度比 |");
        sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var s in codecMatrix)
            sb.AppendLine($"| {s.PathName} | {s.Resolution}@{s.Dpi} | {s.TotalEncodedBytes:N0} | {s.EncodeMsPerFrame:F2} | {s.DecodeOrRenderMsPerFrame:F2} | {s.CpuReadbackBytes:N0} | {s.Metrics.LumaPsnrDb:F2} | {s.Metrics.NeutralBleedMean:F2} | {s.Metrics.NeutralBleedOutliers:N0} | {s.Metrics.EdgeSharpnessRatio:F4} |");
        sb.AppendLine();
        sb.AppendLine("## 3. 剧烈切屏后静态画面渐进式 P 帧精修 (8 Mbps 1080p)");
        sb.AppendLine();
        sb.AppendLine($"- 首帧切换负载：`{transBytes / 1024.0:F1} KiB`；6 帧静态精修合计增量负载：`{settleBytes / 1024.0:F1} KiB`");
        sb.AppendLine($"- 运动停止无精修 (`0 Settle`)：PSNR = `{settle0.LumaPsnrDb:F2} dB`，边缘锐度比 = `{settle0.EdgeSharpnessRatio:F4}`，水平边缘误差 = `{settle0.MeanHorizontalEdgeError:F2}`");
        sb.AppendLine($"- **渐进式静态精修 (`+6 P-Frames`)**：PSNR = **`{settle3.LumaPsnrDb:F2} dB`**，边缘锐度比 = **`{settle3.EdgeSharpnessRatio:F4}`**，水平边缘误差 = **`{settle3.MeanHorizontalEdgeError:F2}`**");
        sb.AppendLine();
        sb.AppendLine("## 4. 客户端 D3D11 视口缩放比例矩阵");
        sb.AppendLine();
        sb.AppendLine("| 视口模式 | 客户区尺寸 | 渲染耗时(ms) | Luma PSNR(dB) | 彩边均值 | 边缘锐度保持率 |");
        sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: |");
        foreach (var v in viewportMatrix)
            sb.AppendLine($"| {v.Mode} | {v.ClientWidth}x{v.ClientHeight} | {v.RenderMs:F2} | {v.Metrics.LumaPsnrDb:F2} | {v.Metrics.NeutralBleedMean:F2} | {v.Metrics.EdgeSharpnessRatio:F4} |");
        return sb.ToString();
    }

    private static uint Rgb(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

    private static nint CreateClearTypeFont(int height, string family) =>
        CreateFontW(height, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5 /* CLEARTYPE_QUALITY */, 0, family);

    private static nint CreateTestHostWindow(int width, int height)
    {
        nint hwnd = CreateWindowExW(0, "STATIC", "RelaxDesk Text Quality Offscreen Host",
            0x00CF0000 | 0x02000000 /* WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN */,
            80, 80, width, height, 0, 0, GetModuleHandleW(null), 0);
        if (hwnd == 0) throw new InvalidOperationException("CreateWindowExW failed");
        ShowWindow(hwnd, 4 /* SW_SHOWNOACTIVATE */);
        return hwnd;
    }

    private static void PumpPendingMessages()
    {
        while (PeekMessageW(out var msg, 0, 0, 0, 1))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmapinfoheader
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int ptX, ptY; }

    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref Bitmapinfoheader pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern nint CreatePen(int iStyle, int cWidth, uint color);
    [DllImport("gdi32.dll")] private static extern bool MoveToEx(nint hdc, int x, int y, nint lppt);
    [DllImport("gdi32.dll")] private static extern bool LineTo(nint hdc, int x, int y);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint hdc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateFontW(int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight, uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet, uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool TextOutW(nint hdc, int x, int y, string lpString, int c);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("user32.dll")] private static extern int FillRect(nint hDc, ref Rect lprc, nint hbr);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool MoveWindow(nint hWnd, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg lpMsg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Msg lpMsg);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? lpModuleName);
}
