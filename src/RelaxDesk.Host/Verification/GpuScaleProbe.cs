using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Host.Verification;

internal static class GpuScaleProbe
{
    public static void Run()
    {
        WindowsInputPrivilege.EnsureOrdinaryProcess();
        var display = new WindowsDisplaySelection(device: null);
        using var capture = new DxgiCaptureBackend(display.Device);
        var frame = capture.Capture(1000) ?? throw new IOException("No initial DXGI frame");
        int width = frame.Width / 4 * 2, height = frame.Height / 4 * 2;
        using var encoder = new H264Encoder(capture, width, height, hardware: true);
        using var decoder = new H264Decoder(width, height, hardware: true);
        var metrics = new PipelineMetrics();
        int decoded = 0;
        for (int i = 0; i < 32; i++)
        {
            if (capture.CachedFrame() is null) throw new IOException("Capture no longer available");
            var packet = encoder.EncodeGpu(i * 10_000_000L / 30, i == 0);
            if (packet is null) continue;
            var timing = encoder.Timing;
            metrics.Add("surface_setup", timing.SurfaceSetupMs);
            metrics.Add("color_submit", timing.ColorSubmitMs);
            metrics.Add("native_encode_total", timing.TotalMs);
            metrics.Frame(packet.Data.Length);
            if (decoder.Decode(packet.Data, packet.Timestamp) is { } pixels &&
                pixels.Length == checked(width * height * 4)) decoded++;
        }
        if (decoded < 24) throw new IOException($"Only {decoded} scaled frames decoded");
        Console.WriteLine($"PASS GPU scale {frame.Width}x{frame.Height} -> {width}x{height} decoded={decoded} {metrics.Report(0, 0)}");
    }
}
