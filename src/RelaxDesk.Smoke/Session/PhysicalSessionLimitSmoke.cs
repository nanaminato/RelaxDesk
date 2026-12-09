using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Smoke.Support;

namespace RelaxDesk.Smoke.Session;

internal static class PhysicalSessionLimitSmoke
{
    public static async Task Run(string application, bool maximum)
    {
        const string user = "session-limit-probe";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var expected = maximum ? SessionEndReason.MaximumDuration : SessionEndReason.InputIdleTimeout;
        var start = ChildProcess.Create(application, "--physical-motion-host-fixture", "--session-limits");
        start.Environment["RELAXDESK_MAX_SESSION_MINUTES"] = maximum ? "1" : "0";
        start.Environment["RELAXDESK_IDLE_SESSION_MINUTES"] = maximum ? "0" : "1";
        start.Environment["RELAXDESK_SERVICE_INPUT"] = "0";
        using var host = Process.Start(start) ?? throw new IOException("Physical session limit Host did not start");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var cancellation = deadline.Token;
        using var probes = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var client = new SessionClient { Network = NetworkMode.Tcp, OpenDeviceKey = () => ECDsa.Create(ECCurve.NamedCurves.nistP256) };
        var stderr = host.StandardError.ReadToEndAsync(cancellation);
        long lastFrame = 0;
        int frames = 0;
        int pongs = 0;
        Task video = Task.CompletedTask, heartbeat = Task.CompletedTask;
        try
        {
            string verifier = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
            await host.StandardInput.WriteLineAsync(verifier.AsMemory(), cancellation);
            await host.StandardInput.FlushAsync(cancellation);
            var listening = await ReadEvent("listening");
            if (listening.GetProperty("address").GetString() != "127.0.0.1")
                throw new IOException("Session limit fixture must listen on loopback");
            string pin = listening.GetProperty("serverFingerprint").GetString() ?? throw new IOException("Missing Host pin");
            var connecting = client.ConnectWithPassword("127.0.0.1", listening.GetProperty("port").GetInt32(), pin, user, password,
                (_, _) => Task.FromResult(false), cancellation);
            var request = await ReadEvent("approval-request");
            string approval = request.GetProperty("sessionId").GetString() ?? throw new IOException("Missing local approval ID");
            if (!request.GetProperty("passwordLogin").GetBoolean()) throw new IOException("Expected password-session approval");
            await host.StandardInput.WriteLineAsync(("APPROVE " + approval).AsMemory(), cancellation);
            await host.StandardInput.FlushAsync(cancellation);
            if ((await ReadEvent("approved")).GetProperty("sessionId").GetString() != approval)
                throw new IOException("Host approved a different session");
            var elapsed = Stopwatch.StartNew();
            var logs = host.StandardOutput.ReadToEndAsync(cancellation);
            await connecting;
            var frame = await client.Video.Read(cancellation);
            if (client.Video.TransportName != "TCP/TLS" || frame.Codec != MediaCodec.H264 || !frame.KeyFrame)
                throw new IOException("Expected an H.264 desktop keyframe over pinned TCP/TLS");
            frames = 1;
            lastFrame = Stopwatch.GetTimestamp();
            await Wire.Write(client.Control, new("display-ready-v2", 1, DisplayGeneration: frame.DisplayGeneration), cancellation);
            video = ObserveVideo();
            heartbeat = SendHeartbeats();
            Packet terminal;
            do { terminal = await SessionControl.Read(client.Control, cancellation); if (terminal.Kind == "pong-v2") pongs++; }
            while (!ConnectionRecovery.IsExplicitEnd(terminal));

            double seconds = elapsed.Elapsed.TotalSeconds;
            double frameAge = Stopwatch.GetElapsedTime(Interlocked.Read(ref lastFrame)).TotalSeconds;
            var ended = new RemoteSessionEndedException(terminal.EndReason);
            if (terminal.EndReason != expected || ConnectionRecovery.CanRetryDesktop(ended, true) ||
                ConnectionRecovery.IsTransient(ended) || seconds is < 55 or > 67 || pongs < 30 || frameAge > 8)
                throw new IOException($"Expected {expected} with live capture and heartbeats, received {terminal.EndReason} after {seconds:F2}s, pongs={pongs}, last_frame_s={frameAge:F2}");

            await probes.CancelAsync();
            await Task.WhenAll(video, heartbeat);
            await host.StandardInput.WriteLineAsync("STOP".AsMemory(), cancellation);
            await host.StandardInput.FlushAsync(cancellation);
            await host.WaitForExitAsync(cancellation);
            string output = await logs;
            if (host.ExitCode != 0 || !output.Contains("session_cleanup native_live_resources=0 input_release_attempted=True", StringComparison.Ordinal))
                throw new IOException("Host release verification failed: " + await stderr);
            Console.WriteLine(FormattableString.Invariant($"PASS physical Host/TLS {expected}: elapsed_s={seconds:F2} frames={frames} pongs={pongs} last_frame_s={frameAge:F2} size={frame.Width}x{frame.Height}, explicit termination, no reconnect, native resources zero"));
        }
        finally
        {
            await probes.CancelAsync();
            if (!host.HasExited) host.Kill(true);
            await host.WaitForExitAsync();
            await Task.WhenAll(video, heartbeat);
        }

        async Task<JsonElement> ReadEvent(string type)
        {
            while (await host.StandardOutput.ReadLineAsync(cancellation) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(line[9..]);
                if (document.RootElement.GetProperty("type").GetString() == type) return document.RootElement.Clone();
            }
            throw new IOException($"Physical session limit Host did not report {type}");
        }

        async Task ObserveVideo()
        {
            try
            {
                while (true)
                {
                    _ = await client.Video.Read(probes.Token);
                    frames++;
                    Interlocked.Exchange(ref lastFrame, Stopwatch.GetTimestamp());
                }
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
        }

        async Task SendHeartbeats()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                long sequence = 1;
                int tick = 0;
                while (await timer.WaitForNextTickAsync(probes.Token))
                {
                    await Wire.Write(client.Control, new("ping-v2", ++sequence), probes.Token);
                    if (++tick % 3 == 0)
                        await Wire.Write(client.Control, new("keyframe-v2", ++sequence), probes.Token);
                }
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
        }
    }
}