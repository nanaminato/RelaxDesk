using System.Diagnostics;
using System.IO;
using RelaxDesk.Smoke.Network;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    internal static void VerifyBitmapProbe(Application app, string hostPath, string mode, bool physicalMotion = false,
        int downstreamMbps = 0, int? framesPerSecond = null, bool steadyState = false)
    {
        const string user = "bitmap-probe";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string verifier = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        bool dll = hostPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(dll ? "dotnet" : hostPath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (dll) start.ArgumentList.Add(hostPath);
        if (physicalMotion) start.ArgumentList.Add("--physical-motion-host-fixture");
        else
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            string backend = mode switch
            {
                "h264-444-policy" or "h264-hardware-policy" => "test-video-codec-policy",
                "h264-444-1440p" => "test-window-resolution",
                _ => "test-hardware"
            };
            foreach (string arg in new[] { "--shell", "127.0.0.1", port.ToString(), backend }) start.ArgumentList.Add(arg);
            start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = verifier;
        }
        using var host = Process.Start(start) ?? throw new IOException("Bitmap probe fixture Host did not start");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(steadyState ? 50 : 40));
        var token = deadline.Token;
        var stderr = host.StandardError.ReadToEndAsync(token);
        try
        {
            if (physicalMotion)
            {
                host.StandardInput.WriteLine(verifier);
                host.StandardInput.Flush();
            }
            var listening = ReadEvent("listening").GetAwaiter().GetResult();
            string pin = listening.GetProperty("serverFingerprint").GetString() ?? throw new IOException("Missing fixture Host pin");
            int port = listening.GetProperty("port").GetInt32();
            if (physicalMotion && (!IPAddress.TryParse(listening.GetProperty("address").GetString(), out var address) ||
                !IPAddress.IsLoopback(address)))
                throw new IOException("The physical motion Host fixture must listen on loopback");
            var encoder = BitmapSessionProbe.EncoderPreference(mode);
            var codec = mode switch
            {
                "rgb" or "rgb-full" or "rgb-refresh" => MediaCodec.DeflateBgra,
                "h264" or "h264-hardware" or "h264-software" or "h264-hardware-policy" => MediaCodec.H264,
                _ => MediaCodec.H264444
            };
            using var motion = physicalMotion ? new ProductionMotionSource(framesPerSecond ?? OfficeMotionClock.DefaultFrameRate,
                integerScroll: codec == MediaCodec.DeflateBgra) : null;
            using var shaped = downstreamMbps > 0 ? new BitmapProbeTransport(port, downstreamMbps) : null;
            var window = new ViewerWindow(new("127.0.0.1", port, pin, password,
                Renderer: mode == "rgb" ? "gpu" : "cpu", Frames: BitmapSessionProbe.RequiredFrames)
                {
                    SavedUserName = user, BitmapProbeCodec = codec, BitmapProbeEncoder = encoder, BitmapProbeRgbFullFrames = mode == "rgb-full",
                    BitmapProbeRgbRefresh = mode == "rgb-refresh",
                    BitmapProbeMotion = motion, BitmapProbeTransport = shaped, BitmapProbeFrameRate = framesPerSecond,
                    BitmapProbeSteadyState = steadyState
                });
            window._sessionDeviceKeyForVerification = () => ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var output = Task.Run(async () =>
            {
                var request = await ReadEvent("approval-request");
                string? sessionId = request.GetProperty("sessionId").GetString();
                if (physicalMotion && (!request.GetProperty("passwordLogin").GetBoolean() || string.IsNullOrEmpty(sessionId)))
                    throw new IOException("Expected a local password-session approval for the motion probe");
                await host.StandardInput.WriteLineAsync("APPROVE " + sessionId);
                await host.StandardInput.FlushAsync(token);
                if (physicalMotion)
                {
                    var approved = await ReadEvent("approved");
                    if (approved.GetProperty("sessionId").GetString() != sessionId)
                        throw new IOException("The Host approved a different session than the motion probe");
                }
                return await host.StandardOutput.ReadToEndAsync(token);
            }, token);
            if (motion is not null)
            {
                window.Topmost = false;
                app.MainWindow = window;
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                motion.Start();
            }
            app.Run(window);
            host.StandardInput.WriteLine("STOP");
            host.StandardInput.Flush();
            host.WaitForExitAsync(token).GetAwaiter().GetResult();
            string log = output.GetAwaiter().GetResult();
            if (host.ExitCode != 0 || !log.Contains("native_live_resources=0", StringComparison.Ordinal))
                throw new IOException("Bitmap probe fixture Host cleanup failed: " + stderr.GetAwaiter().GetResult());
            if (physicalMotion)
            {
                var lines = log.Split('\n');
                foreach (var capture in lines.Select(line => line.TrimEnd())
                    .Where(line => line.StartsWith("capture_color {", StringComparison.Ordinal) && line.EndsWith('}')))
                    Console.WriteLine("bitmap_motion_host " + capture);
                var media = lines.Single(line => line.StartsWith("media ", StringComparison.Ordinal)).TrimEnd();
                Console.WriteLine("bitmap_motion_host " + media);
                if (Environment.ExitCode == 0)
                {
                    shaped?.Report(token);
                    Console.WriteLine("PASS production Host admission and physical motion capture over pinned TLS");
                }
            }
            else Console.WriteLine("PASS bitmap probe fixture used pinned password login and local approval over TLS");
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

    private sealed class BitmapProbeTransport : ISessionTransport, IDisposable
    {
        private readonly int _hostPort;
        private readonly int _downstreamMbps;
        private readonly NetworkImpairmentRelay.SharedBudget _budget;
        private readonly NetworkImpairmentRelay _relay;

        public BitmapProbeTransport(int hostPort, int downstreamMbps)
        {
            this._hostPort = hostPort;
            this._downstreamMbps = downstreamMbps;
            _budget = new(downstreamMbps * 125_000);
            try { _relay = new(hostPort, connections: 1, initialDownstreamBudget: _budget); }
            catch { _budget.Dispose(); throw; }
        }

        public ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
        {
            if (host != "127.0.0.1" || port != _hostPort)
                throw new IOException("The motion bandwidth fixture only accepts its own loopback Host");
            int destination = kind == SessionStreamKind.Video ? _relay.Port : port;
            return DirectTcpSessionTransport.Instance.OpenAsync(host, destination, kind, cancellation);
        }

        public void Report(CancellationToken cancellation)
        {
            long bytes = _relay.Connected(0, cancellation).GetAwaiter().GetResult().DownstreamBytes;
            if (bytes <= 0) throw new IOException("The motion bandwidth fixture did not forward video traffic");
            Console.WriteLine($"bitmap_motion_link video_downstream_mbps={_downstreamMbps} tls_bytes={bytes}");
        }

        public void Dispose()
        {
            try { _relay.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            finally { _budget.Dispose(); }
        }
    }
}
