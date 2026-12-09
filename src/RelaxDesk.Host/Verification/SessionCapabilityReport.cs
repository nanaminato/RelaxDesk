using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Host.Verification;

/// <summary>
/// In-session capability report used by the RDP loopback validation. Runs as
/// the target Windows user inside the re-attached session and records what the
/// real Host would get: session/desktop state, display topology, DXGI/WGC/GDI
/// capture, hardware codec availability and ordinary input token state.
/// UAC and secure desktop behaviour is *not* proven here and is reported as
/// untested.
/// </summary>
static class SessionCapabilityReport
{
    public static void Write(string path)
    {
        var report = new Dictionary<string, object?>
        {
            ["version"] = RelaxDesk.Core.BuildIdentity.Display,
            ["utc"] = DateTimeOffset.UtcNow,
            ["process"] = Environment.ProcessId,
            ["uac"] = "NOT_TESTED",
            ["secureDesktop"] = "NOT_TESTED"
        };
        Capture(report, "session", () => WindowsSessionAccess.Read());
        Capture(report, "displays", () => WindowsDisplays.Enumerate());
        Capture(report, "captureDiagnostics", () => Parse(GraphicsDiagnostics.CaptureJson()));
        Capture(report, "codecCapabilities", () => Parse(GraphicsDiagnostics.CodecCapabilitiesJson()));
        Capture(report, "inputToken", () =>
        {
            WindowsInputPrivilege.EnsureOrdinaryProcess();
            return new { ordinary = true };
        });
        Capture(report, "capture", () => Sample(new GdiCaptureBackend(), "gdi"));
        Capture(report, "captureGdi", () => Sample(new GdiCaptureBackend(), "gdi"));
        Capture(report, "captureDxgi", () => Sample(new DxgiCaptureBackend(), "dxgi"));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("capability_report=" + Path.GetFullPath(path));
    }

    private static void Capture(Dictionary<string, object?> report, string name, Func<object?> read)
    {
        try { report[name] = read(); }
        catch (Exception error)
        {
            report[name] = new { error = error.GetType().Name, message = error.Message, hresult = $"0x{error.HResult:X8}" };
        }
    }

    private static object Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static object Sample(ICaptureBackend backend, string kind)
    {
        using (backend)
        {
            var times = new List<double>(10);
            long bytes = 0;
            int frames = 0, width = 0, height = 0;
            for (int index = 0; index < 10; index++)
            {
                var timer = Stopwatch.StartNew();
                CapturedFrame? frame = backend.Capture(200);
                if (frame is null) { times.Add(timer.Elapsed.TotalMilliseconds); continue; }
                byte[] pixels = backend.ReadPixels(frame);
                times.Add(timer.Elapsed.TotalMilliseconds);
                width = frame.Width;
                height = frame.Height;
                using var buffer = new MemoryStream();
                using (var zip = new DeflateStream(buffer, CompressionLevel.Fastest, true)) zip.Write(pixels);
                bytes += buffer.Length;
                frames++;
            }
            times.Sort();
            return new
            {
                backend = kind,
                frames,
                width,
                height,
                captureP50Ms = Math.Round(times[times.Count / 2], 2),
                captureP95Ms = Math.Round(times[Math.Max(0, (int)(times.Count * 0.95) - 1)], 2),
                meanCompressedBytes = frames == 0 ? 0 : bytes / frames
            };
        }
    }
}
