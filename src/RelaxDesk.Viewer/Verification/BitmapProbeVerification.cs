using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    internal static void VerifyBitmapProbe(Application app, string hostPath, string mode)
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        const string user = "bitmap-probe";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        bool dll = hostPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(dll ? "dotnet" : hostPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (dll) start.ArgumentList.Add(hostPath);
        foreach (string arg in new[] { "--shell", "127.0.0.1", port.ToString(),
            mode == "h264-444-policy" ? "test-video-codec-policy" : "test-hardware" }) start.ArgumentList.Add(arg);
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        using var host = Process.Start(start) ?? throw new IOException("Bitmap probe fixture Host did not start");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var stderr = host.StandardError.ReadToEndAsync(token);
        try
        {
            var listening = ReadEvent("listening").GetAwaiter().GetResult();
            string pin = listening.GetProperty("serverFingerprint").GetString() ?? throw new IOException("Missing fixture Host pin");
            var codec = mode == "h264" ? MediaCodec.H264 : MediaCodec.H264444;
            var window = new ViewerWindow(new("127.0.0.1", port, pin, password, Frames: BitmapSessionProbe.RequiredFrames)
                { SavedUserName = user, BitmapProbeCodec = codec });
            window.sessionDeviceKeyForVerification = () => ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var output = Task.Run(async () =>
            {
                var request = await ReadEvent("approval-request");
                await host.StandardInput.WriteLineAsync("APPROVE " + request.GetProperty("sessionId").GetString());
                await host.StandardInput.FlushAsync(token);
                return await host.StandardOutput.ReadToEndAsync(token);
            }, token);
            app.Run(window);
            host.StandardInput.WriteLine("STOP");
            host.StandardInput.Flush();
            host.WaitForExitAsync(token).GetAwaiter().GetResult();
            string log = output.GetAwaiter().GetResult();
            if (host.ExitCode != 0 || !log.Contains("native_live_resources=0", StringComparison.Ordinal))
                throw new IOException("Bitmap probe fixture Host cleanup failed: " + stderr.GetAwaiter().GetResult());
            Console.WriteLine("PASS bitmap probe fixture used pinned password login and local approval over TLS");
        }
        finally
        {
            if (!host.HasExited) host.Kill(true);
        }

        async Task<JsonElement> ReadEvent(string type)
        {
            while (await host.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[9..]);
                if (json.RootElement.GetProperty("type").GetString() == type) return json.RootElement.Clone();
            }
            throw new IOException($"Bitmap probe fixture missing event {type}");
        }
    }
}
