using System.Runtime.InteropServices;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Interop;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Verification;

public static class HdrMain10Verification
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    // Explicit manual probe. Never save a desktop frame or send it over a socket.
    public static void RunLocal()
    {
        using var capture = new DxgiCaptureBackend();
        if (!capture.RetainHdr(true)) throw new NotSupportedException("Requires an active HDR WGC display");
        var frame = capture.Capture(1000) ?? throw new IOException("No WGC frame");
        var (w, h) = VideoSettingsProtocol.EncodedSize(frame.Width, frame.Height, 720);
        using (var encoder = new H264Encoder(capture, w, h, hardware: true, hevc: true, hdr: true))
        {
            var sample = encoder.EncodeGpu(0, true);
            if (sample is not { KeyFrame: true } || !HevcHdrFormat.TryPreparePqKeyFrame(sample.Data, out var prepared))
                throw new InvalidDataException("Invalid Main10 WGC keyframe");
            using var decoder = new H264Decoder(w, h, hardware: true, hevc: true, hdr: true);
            using var surface = decoder.DecodeGpu(prepared, 0);
            if (surface is null) throw new IOException("No P010 WGC surface");
            Console.WriteLine($"PASS local WGC {frame.Width}x{frame.Height} -> Main10 PQ {w}x{h} -> P010");
        }
        capture.RetainHdr(false);
        using (var sdr = new H264Encoder(capture, w, h, hardware: true, hevc: true))
        {
            var sample = sdr.EncodeGpu(0, true);
            if (sample is not { KeyFrame: true } || HevcHdrFormat.IsMain10Pq(sample.Data))
                throw new InvalidDataException("Expected SDR fallback");
            using var decoder = new H264Decoder(w, h, hardware: true, hevc: true);
            using var surface = decoder.DecodeGpu(sample.Data, 0);
            if (surface is null) throw new IOException("No NV12 output after SDR fallback");
            Console.WriteLine("PASS same capture -> SDR tone mapping -> HEVC Main -> NV12");
        }
        // Only show the synthetic luminance staircase in a small non-activating window.
        nint window = CreateWindowExW(0x08000080, "STATIC", "RelaxDesk HDR probe", 0x90000000,
            20, 20, 320, 180, 0, 0, 0, 0);
        if (window == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try { Run(window: window); }
        finally { DestroyWindow(window); }
    }

    public static void Run(string? samplePath = null, nint window = 0)
    {
        NativeMethods.Check(NativeMethods.rd_hdr_main10_probe(0, out _, out _));
        Console.WriteLine("PASS FP16 -> P010 GPU ramp (0, 80, 203, 1000, 4000 nits), PQ levels and neutral chroma");
        NativeMethods.Check(NativeMethods.rd_hdr_main10_probe(1, out nint data, out uint bytes));
        if (bytes is 0 or > MediaProtocol.PayloadLimit) throw new InvalidDataException("Invalid Main10 sample size");
        byte[] packet = new byte[bytes];
        Marshal.Copy(data, packet, 0, packet.Length);
        if (!HevcHdrFormat.TryPreparePqKeyFrame(packet, out var prepared))
            throw new InvalidDataException("Hardware SPS does not confirm Main10 4:2:0 limited BT.2020 PQ");
        if (samplePath is not null)
        {
            using var file = new FileStream(samplePath, FileMode.CreateNew, FileAccess.Write);
            file.Write(prepared);
        }
        Console.WriteLine($"PASS Main10 4:2:0 limited BT.2020 PQ hardware keyframe ({prepared.Length} bytes)");
        using var decoder = new H264Decoder(1280, 720, hardware: true, hevc: true, hdr: true);
        using var surface = decoder.DecodeGpu(prepared, 0);
        if (surface is null) throw new IOException("No decoded P010 surface");
        Console.WriteLine("PASS Main10 hardware decode to P010");
        if (window == 0) return;
        using var renderer = new D3D11Renderer(surface, window);
        var levels = renderer.ReadHdrRampForTest(surface);
        Console.WriteLine("scRGB reference nits before composition: " + string.Join(", ", levels));
        float[] expected = [0, 80, 203, 1000, 4000];
        for (int i = 0; i < expected.Length; i++)
            if (!float.IsFinite(levels[i]) || Math.Abs(levels[i] - expected[i]) > Math.Max(2, expected[i] * 0.05))
                throw new InvalidDataException($"Unexpected scRGB level at step {i}");
        for (int i = 0; i < 30; i++)
        {
            if (renderer.Present(surface, [], showPointer: false))
            {
                Console.WriteLine("PASS synthetic HDR ramp -> FP16 scRGB swapchain Present");
                return;
            }
            Thread.Sleep(10);
        }
        throw new IOException("No scRGB present");
    }
}
