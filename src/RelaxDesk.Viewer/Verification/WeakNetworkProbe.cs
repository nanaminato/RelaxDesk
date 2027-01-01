using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Smoke.Network;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Transfers;

namespace RelaxDesk.Viewer.Verification;

internal sealed class WeakNetworkProbe(string viewerVariant, string networkProfile)
{
    private MediaLink? _link;
    private readonly Stopwatch _clock = new();
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly List<object> _samples = [];
    private SessionClient? _client;
    private object? _control;

    internal IQuicDatagrams Connect(IPEndPoint endpoint, X509Certificate2 certificate) =>
        WindowsQuicDatagrams.Connect(_link!.RouteUdp(endpoint), certificate);

    internal void Frame(SessionClient client, MediaFrame frame, bool hardware, string? transport, VideoSettings? quality)
    {
        lock (_gate)
        {
            _client ??= client;
            _control ??= client.Control;
            var paths = client.ReadConfirmedPaths();
            _samples.Add(new { ms = _clock.Elapsed.TotalMilliseconds, frame.Sequence, frame.Width, frame.Height,
                frame.KeyFrame, frame.VideoGeneration, codec = frame.Codec.ToString(), hardware,
                transport, quality, file = client.FilePath.ToString(), bytes = frame.Data.Length, video = paths?.Video.ToString(), control = paths?.Control.ToString(),
                sameSession = ReferenceEquals(_client, client) && ReferenceEquals(_control, client.Control), revision = client.VideoTransportRevision });
            _first.TrySetResult();
        }
    }

    internal void Interrupted(Exception error)
    {
        // Preserve the first failure even if the production UI is reconnecting.
        // Never emit credentials, network addresses or wire payloads.
        Console.Error.WriteLine(JsonSerializer.Serialize(new
        {
            viewerVariant, networkProfile, ms = _clock.Elapsed.TotalMilliseconds,
            pid = Environment.ProcessId, failure = error.GetType().Name, cause = error.GetBaseException().GetType().Name,
            stack = error.GetBaseException().StackTrace
        }));
        Console.Error.Flush();
    }

    internal void Pong(double rtt)
    {
        lock (_gate) _samples.Add(new { ms = _clock.Elapsed.TotalMilliseconds, rtt });
    }

    internal async Task Run(string hostPath, Func<int, string, string, string, Task> connect, Action stop, Func<FileTransferQueue?> files)
    {
        bool chart = Environment.GetEnvironmentVariable("RELAXDESK_VIEWER_NETWORK_CHART") == "1";
        var (rate, delay, loss) = networkProfile switch
        {
            "B" or "files" => (250_000, 60, .02),
            "outage" => (250_000, 0, 1d),
            "C" => (100_000, 100, .05),
            _ => throw new ArgumentException("Expected profile B, C, files or outage")
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(145));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        const string user = "weak-network";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var start = new ProcessStartInfo(Path.GetFullPath(hostPath))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (hostPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(start.FileName);
            start.FileName = "dotnet";
        }
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Weak-");
        var destination = root.CreateSubdirectory("destination");
        string source = Path.Combine(root.FullName, "network.bin");
        string received = Path.Combine(destination.FullName, Path.GetFileName(source));
        if (networkProfile == "files")
            await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(4 * 1024 * 1024), ct);
        foreach (string arg in new[] { "--shell", "--file-root", destination.FullName, "127.0.0.1", port.ToString(), chart ? "test-clipboard-files" : "test-window-resolution" })
            start.ArgumentList.Add(arg);
        if (chart)
        {
            start.Environment["RD_VIDEO_QUALITY"] = "2";
            start.Environment["RD_VIDEO_FEC"] = "6";
        }
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        using var host = Process.Start(start) ?? throw new IOException("Synthetic host failed to start");
        using var events = host.StandardOutput;
        using var approvals = host.StandardInput;
        using var budget = new NetworkImpairmentRelay.SharedBudget(rate);
        await using var proxy = new NetworkImpairmentRelay(port, 5);
        await using var link = _link = new MediaLink(budget, TimeSpan.FromMilliseconds(delay), loss);
        Task? running = null;
        Task? drain = null;
        try
        {
            var pin = (await Event("listening")).GetProperty("serverFingerprint").GetString()!;
            _clock.Start();
            running = connect(proxy.Port, pin, user, password);
            var approval = await Event("approval-request");
            if (string.IsNullOrEmpty(approval.GetProperty("deviceFingerprint").GetString()))
                throw new IOException("Missing device proof");
            await approvals.WriteLineAsync("APPROVE " + approval.GetProperty("sessionId").GetString());
            await approvals.FlushAsync(ct);
            drain = events.ReadToEndAsync();
            await _first.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            var control = await proxy.Connected(0, ct);
            link.Tcp = await proxy.Connected(1, ct);
            var results = new List<object>();
            var progress = new List<object>();
            FileTransferQueue? transfer = null;
            double begin;
            lock (_gate)
            {
                _samples.Clear();
                begin = _clock.Elapsed.TotalMilliseconds;
            }
            foreach (var (phase, seconds) in new[] { ("baseline", 12), ("impaired", 45), ("recovery", 42) })
            {
                var controlSamples = new List<object>();
                void SampleControl() => controlSamples.Add(new
                {
                    ms = _clock.Elapsed.TotalMilliseconds,
                    control.UpstreamBytes, control.DownstreamBytes, control.Closed, hostExited = host.HasExited
                });
                SampleControl();
                var before = link.Evidence();
                link.SetImpaired(phase == "impaired");
                var deadline = Task.Delay(seconds * 1000, ct);
                if (phase == "impaired" && networkProfile == "files")
                {
                    transfer = files() ?? throw new IOException("No approved file channel");
                    await transfer.EnqueueUploads([source], "", ct);
                }
                while (!deadline.IsCompleted)
                {
                    if (transfer is not null)
                    {
                        if (!ReferenceEquals(transfer, files())) throw new IOException("File channel replaced");
                        var status = transfer.Status();
                        progress.Add(new { ms = _clock.Elapsed.TotalMilliseconds, status.CompletedBytes,
                            status.TotalBytes, status.Failed, status.Completed });
                    }
                    var tick = Task.Delay(1000, ct);
                    if (await Task.WhenAny(running, deadline, tick) == running)
                        throw new IOException("Unexpected Viewer disconnect");
                    SampleControl();
                }
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    double end = _clock.Elapsed.TotalMilliseconds;
                    results.Add(new { viewerVariant, networkProfile, chart, phase, begin, end, before,
                        after = link.Evidence(), controlSamples, samples = _samples.ToArray() });
                    begin = end;
                    _samples.Clear();
                }
            }
            foreach (var result in results)
                Console.WriteLine("weak_phase " + JsonSerializer.Serialize(result));
            if (networkProfile == "files")
            {
                var status = transfer!.Status();
                bool verified = status.Completed == 1 && File.Exists(received) &&
                    SHA256.HashData(await File.ReadAllBytesAsync(source, ct)).AsSpan().SequenceEqual(
                        SHA256.HashData(File.ReadAllBytes(received)));
                Console.WriteLine("weak_file " + JsonSerializer.Serialize(new { verified, status.CompletedBytes, progress }));
                if (!verified) throw new IOException("Incomplete upload or content mismatch");
            }
            Console.Out.Flush();
        }
        finally
        {
            stop();
            if (!host.HasExited) host.Kill(true);
            await host.WaitForExitAsync();
            if (drain is not null) await drain;
            root.Delete(true);
            if (running is not null) await running.WaitAsync(TimeSpan.FromSeconds(10));
        }

        async Task<JsonElement> Event(string name)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            while (await events.ReadLineAsync(limit.Token) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[9..]);
                if (json.RootElement.GetProperty("type").GetString() == name) return json.RootElement.Clone();
            }
            throw new IOException("Missing " + name);
        }
    }
}
