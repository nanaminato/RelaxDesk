using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RelaxDesk.Smoke.Support;

namespace RelaxDesk.Smoke.Media;

internal static class WpfSmoke
{
    public static async Task Run(string hostPath, string viewerPath, string mode = "hardware-cpu", int frames = 60, bool fixedBudget = false)
    {
        bool approvalOnly = mode.StartsWith("approval-", StringComparison.Ordinal);
        bool requireUdp = mode is "udp-cpu" or "desktop-gpu-udp";
        bool desktopRecovery = mode == "desktop-gpu-auto-recovery";
        bool autoRecovery = mode == "auto-recovery-cpu" || desktopRecovery;
        bool desktopSample = mode is "desktop-gpu-sample" or "desktop-gpu-udp";
        bool videoSettings = mode == "gpu-static-settings";
        if (fixedBudget && (desktopSample || autoRecovery || videoSettings || mode == "cpu-idle-long"))
            throw new ArgumentException($"Use --wpf for timed mode '{mode}'; --wpf-budget stops at a fixed frame count.");
        string backend = videoSettings ? "test-video-settings-static" : mode == "approval-fallback-cpu" ? "test-runtime-fallback" : mode is "deflate" or "gpu-fallback" ? "test-deflate" : mode == "software" ? "test-software" : (mode == "desktop-gpu" || desktopSample || desktopRecovery) ? "dxgi" : mode == "gpu-resolution" ? "test-resolution" : mode is "gpu-idle" or "cpu-idle-long" ? "test-idle" : "test-hardware";
        bool gpu = mode.StartsWith("gpu", StringComparison.Ordinal) || mode == "desktop-gpu" || desktopSample || desktopRecovery;
        if (mode == "desktop-gpu" || desktopSample || desktopRecovery) frames = 1;
        switch (mode)
        {
            case "gpu-close":
                frames = 10;
                break;
            case "gpu-idle":
            case "cpu-idle-long":
                frames = 1;
                break;
        }

        if (videoSettings) frames = 2;
        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var start = ChildProcess.Create(hostPath, "127.0.0.1", port.ToString(), backend);
        using var host = Process.Start(start) ?? throw new IOException("Host launch failed");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(mode == "cpu-idle-long" || desktopSample ? 45 : Math.Max(30, frames / 10 + 15)));
        Process? viewer = null;
        try
        {
            ChildProcess.Report(host, "host");
            string fingerprint = (await host.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new IOException("No fingerprint")).Split(": ")[1];
            string token = (await host.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new IOException("No token")).Split(": ")[1];
            string connectionLine = await host.StandardOutput.ReadLineAsync(timeout.Token) ?? ""; await Task.Delay(100, timeout.Token);
            var viewerStart = ChildProcess.Create(viewerPath, "--render-smoke");
            viewer = Process.Start(viewerStart) ?? throw new IOException("Viewer launch failed");
            ChildProcess.Report(viewer, "viewer");
            await viewer.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { Host = "127.0.0.1", Port = port, Fingerprint = approvalOnly ? "" : fingerprint, Token = approvalOnly ? "" : token, ConnectionCode = !approvalOnly && connectionLine.StartsWith("Connection code: ", StringComparison.Ordinal) ? connectionLine[17..] : null, Renderer = gpu ? "gpu" : "cpu", HardwareDecode = mode != "software", Frames = frames, ExerciseWindow = mode == "gpu-window", RequireGpu = gpu && mode is not ("gpu-fallback" or "gpu-device-fallback"), SimulateDeviceLoss = mode == "gpu-device-fallback", SimulateGap = mode == "gpu-recovery", IdleRepaintTest = mode == "gpu-idle", IdleSessionTest = mode == "cpu-idle-long" || desktopSample, DesktopSample = desktopSample, FixedMediaBudget = fixedBudget, CloseWhileStreaming = mode == "gpu-close", RequireUdp = requireUdp, AutoRecoveryTest = autoRecovery, VideoSettingsTest = videoSettings })); await viewer.StandardInput.FlushAsync();
            var approval = host.StandardOutput.ReadLineAsync(timeout.Token).AsTask();
            var viewerExit = viewer.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(approval, viewerExit) == viewerExit)
                throw new IOException($"Viewer exited before approval ({viewer.ExitCode}): {await viewer.StandardError.ReadToEndAsync(timeout.Token)}");
            string prompt = await approval ?? throw new IOException("Missing approval request");
            if (!prompt.Contains("APPROVE")) throw new IOException("No consent");
            await host.StandardInput.WriteLineAsync("APPROVE"); await host.StandardInput.FlushAsync();
            await viewer.WaitForExitAsync(timeout.Token);
            string output = await viewer.StandardOutput.ReadToEndAsync(timeout.Token); Console.WriteLine(output);
            bool desktop = Path.GetFileNameWithoutExtension(viewerPath) == "RelaxDesk.Viewer.Desktop";
            if (viewer.ExitCode != 0 || !output.Contains(desktop ? "PASS Avalonia " : "PASS WPF "))
                throw new IOException(await viewer.StandardError.ReadToEndAsync(timeout.Token));
            if (desktop || output.Contains("viewer_result ", StringComparison.Ordinal))
            {
                string result = output.Split('\n').Single(line => line.StartsWith("viewer_result ", StringComparison.Ordinal));
                using var document = JsonDocument.Parse(result["viewer_result ".Length..]);
                var data = document.RootElement;
                if (data.GetProperty("pid").GetInt32() != viewer.Id ||
                    data.GetProperty("client").GetString() != (desktop ? "avalonia" : "wpf") ||
                    data.GetProperty("submitted").GetInt64() <= 0 ||
                    (mode == "gpu" && (data.GetProperty("scenario").GetString() != mode ||
                        data.GetProperty("renderer").GetString() != "d3d11" ||
                        fixedBudget && (data.GetProperty("received").GetInt64() != frames ||
                            data.GetProperty("submitted").GetInt64() < frames * .9))))
                    throw new IOException("Viewer result does not match the launched process or requested scenario");
            }
            if (videoSettings)
            {
                var sample = output.Split('\n').SingleOrDefault(line => line.StartsWith("video_settings_probe ", StringComparison.Ordinal));
                if (sample is null || !sample.Contains("generation=2 ", StringComparison.Ordinal) ||
                    !sample.Contains("idle_window_frames=0 ", StringComparison.Ordinal))
                    throw new IOException("Static video settings probe did not measure the second generation after an idle interval");
            }
            var disconnect = Stopwatch.StartNew(); await host.WaitForExitAsync(timeout.Token); Console.WriteLine($"host_after_viewer_exit_ms={disconnect.Elapsed.TotalMilliseconds:F2}"); string hostOutput = await host.StandardOutput.ReadToEndAsync(timeout.Token); Console.WriteLine(hostOutput);
            if (mode == "approval-fallback-cpu" && (!hostOutput.Contains("recoverable_encoder_error") || !hostOutput.Contains("hardware_encode=False") || hostOutput.Split("recoverable_encoder_error").Length != 2)) throw new IOException("WPF path did not exercise one hardware-to-software fallback");
            if (requireUdp && !hostOutput.Contains("media_transport=UDP", StringComparison.Ordinal)) throw new IOException("WPF media did not use UDP");
            if (host.ExitCode != 0) throw new IOException(await host.StandardError.ReadToEndAsync(timeout.Token));
        }
        finally { if (viewer is { HasExited: false }) viewer.Kill(true); viewer?.Dispose(); if (!host.HasExited) host.Kill(true); }
    }
}