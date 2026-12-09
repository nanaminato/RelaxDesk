using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Transfers;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private Action<SessionClient>? _fileConnectionForVerification;

    internal static void VerifyFileReattach(Application app, string hostPath, string output, bool controlFallback = false, bool ipv6 = false)
    {
        const string user = "file-recovery-fixture";
        string password = Guid.NewGuid().ToString("N");
        string root = Path.Combine(Path.GetFullPath(output), "file-reattach-" + Guid.NewGuid().ToString("N"));
        string hostRoot = Path.Combine(root, "host");
        Directory.CreateDirectory(hostRoot);
        string source = Path.Combine(root, "transfer.bin");
        byte[] payload = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        File.WriteAllBytes(source, payload);
        var address = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        string loopback = address.ToString();
        using var reservation = new TcpListener(address, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        string executable = Path.GetFullPath(hostPath);
        bool managed = executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(managed ? "dotnet" : executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (managed) start.ArgumentList.Add(executable);
        foreach (string arg in new[] { "--shell", "--file-root", hostRoot, loopback, port.ToString(), "test-clipboard-files" })
            start.ArgumentList.Add(arg);
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        using var host = Process.Start(start) ?? throw new IOException("Fixture Host did not start");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int approvals = 0;
        var hostErrors = host.StandardError.ReadToEndAsync(ct);
        var hostEvents = Task.Run(async () =>
        {
            while (await host.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var message = JsonDocument.Parse(line[9..]);
                var data = message.RootElement;
                if (data.GetProperty("type").GetString() == "listening")
                    ready.TrySetResult(data.GetProperty("serverFingerprint").GetString()!);
                if (data.GetProperty("type").GetString() != "approval-request") continue;
                Interlocked.Increment(ref approvals);
                await host.StandardInput.WriteLineAsync("APPROVE " + data.GetProperty("sessionId").GetString());
                await host.StandardInput.FlushAsync(ct);
            }
            ready.TrySetException(new IOException("Fixture Host closed before listening"));
        });
        var window = new ViewerWindow { ShowActivated = false };
        window.ConfigureManagedSessionFixture();
        window.gpuRendering.IsChecked = false;
        window.SelectFileRateForVerification(2);
        SessionClient? connection = null;
        window._fileConnectionForVerification = observed => connection = observed;
        Task<ViewerWindow.AttemptResult>? running = null;

        async Task Until(Func<bool> condition)
        {
            while (!condition())
            {
                if (running?.IsCompleted == true)
                    throw new IOException("Viewer stopped during file reattachment", (await running).Error);
                await Task.Delay(15, ct);
            }
        }

        window.Loaded += async (_, _) =>
        {
            try
            {
                string pin = await ready.Task.WaitAsync(ct);
                var target = new ViewerWindow.ConnectionTarget(loopback, port, true, pin, password,
                    SessionCapabilities.All, Network: controlFallback ? NetworkMode.Auto : NetworkMode.Tcp,
                    FullControl: true, UserName: user, RgbLossless: true);
                running = window.ConnectVideoAttempt(target, null, ct, () => { });
                await Until(() => window._smokeFrames > 0 && window._fileQueue is not null && connection is not null);
                if (connection is not { SupportsFileRecovery: true, Data: { } oldFile })
                    throw new IOException("Viewer did not negotiate file reattachment");
                if (connection.DirectControlEndpoint != new ConnectionEndpoint(loopback, port))
                    throw new IOException("Viewer connected to an unexpected control endpoint");
                var oldControl = connection.Control;
                var oldVideo = connection.Video;
                if (controlFallback)
                {
                    if (!connection.SupportsControlFallback || !connection.ControlUsesQuic || oldVideo.TransportName != "UDP")
                        throw new IOException("Viewer did not negotiate QUIC control fallback");
                    int before = window._smokeFrames;
                    long controlCutAt = Stopwatch.GetTimestamp();
                    oldControl.Dispose();
                    await Until(() => !connection.ControlUsesQuic);
                    double handoffMs = Stopwatch.GetElapsedTime(controlCutAt).TotalMilliseconds;
                    await Until(() => window._smokeFrames > before + 3);
                    if (connection.Video.TransportName != "UDP" || !ReferenceEquals(connection.Video, oldVideo) ||
                        !ReferenceEquals(connection.Data, oldFile) || Volatile.Read(ref approvals) != 1)
                        throw new IOException("WPF did not preserve video and files during control fallback");
                    Console.WriteLine($"PASS WPF replaced failed QUIC control with original TLS in {handoffMs:F1} ms while UDP video and file attachment continued");
                    if (ipv6) Console.WriteLine("PASS WPF IPv6 loopback session retained UDP video after control fallback");
                    await Finish();
                    return;
                }
                if (oldVideo.TransportName != "TCP/TLS")
                    throw new IOException("Viewer did not establish the expected TCP video stream");
                var originalQueue = window._fileQueue!;
                var id = Enumerable.Single<Guid>((await originalQueue.EnqueueUploads([source], "", ct)));
                await Until(() => Enumerable.Any<TransferJobSnapshot>(originalQueue.Snapshot(), job => job.Id == id && job.CompletedBytes >= 128 * 1024));
                int frameAtCut = window._smokeFrames;
                long cutAt = Stopwatch.GetTimestamp();
                oldFile.Dispose();
                await Until(() => window._fileQueue is { } queue && !ReferenceEquals(queue, originalQueue) &&
                    Enumerable.Any<TransferJobSnapshot>(queue.Snapshot(), job => job.Id == id && job.State == TransferJobState.Completed));
                var restored = Enumerable.Single<TransferJobSnapshot>(window._fileQueue!.Snapshot(), job => job.Id == id);
                byte[] received = await File.ReadAllBytesAsync(Path.Combine(hostRoot, "transfer.bin"), ct);
                bool matchingHash = SHA256.HashData(received).SequenceEqual(SHA256.HashData(payload));
                if (restored.ResumedFrom <= 0 || restored.ResumedFrom >= payload.Length ||
                    !matchingHash ||
                    ReferenceEquals(connection.Data, oldFile) || !ReferenceEquals(connection.Control, oldControl) ||
                    !ReferenceEquals(connection.Video, oldVideo) || window._smokeFrames <= frameAtCut || Volatile.Read(ref approvals) != 1)
                    throw new IOException($"WPF file recovery mismatch: offset={restored.ResumedFrom}, hash={matchingHash}, " +
                        $"new_file={!ReferenceEquals(connection.Data, oldFile)}, same_control={ReferenceEquals(connection.Control, oldControl)}, " +
                        $"same_video={ReferenceEquals(connection.Video, oldVideo)}, frames_after_cut={window._smokeFrames - frameAtCut}, approvals={Volatile.Read(ref approvals)}");
                Console.WriteLine($"PASS WPF kept the same upload job, resumed at byte {restored.ResumedFrom}, and matched SHA-256 in {Stopwatch.GetElapsedTime(cutAt).TotalMilliseconds:F1} ms with live video and original control");
                if (ipv6) Console.WriteLine("PASS WPF IPv6 loopback session retained TCP video and control during file reattachment");
                await Finish();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 1;
                window.StopConnection();
                if (running is not null) try { await running; } catch { }
                window.Close();
                app.Shutdown(1);
            }
        };

        async Task Finish()
        {
            window.StopConnection();
            await running!;
            await host.StandardInput.WriteLineAsync("STOP");
            await host.StandardInput.FlushAsync(ct);
            window.Close();
            app.Shutdown();
        }

        try
        {
            app.Run(window);
            if (Environment.ExitCode != 0) return;
            host.WaitForExitAsync(ct).GetAwaiter().GetResult();
            hostEvents.GetAwaiter().GetResult();
            if (host.ExitCode != 0) throw new IOException(hostErrors.GetAwaiter().GetResult());
        }
        finally { if (!host.HasExited) host.Kill(true); }
    }
}
