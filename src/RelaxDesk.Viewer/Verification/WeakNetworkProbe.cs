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

    internal void Pong(double rtt)
    {
        lock (_gate) _samples.Add(new { ms = _clock.Elapsed.TotalMilliseconds, rtt });
    }

    internal async Task Run(string hostPath, Func<int, string, string, string, Task> connect, Action stop)
    {
        var (rate, delay, loss) = networkProfile switch
        {
            "B" => (250_000, 60, .02),
            "outage" => (250_000, 0, 1d),
            "C" => (100_000, 100, .05),
            _ => throw new ArgumentException("Expected profile B, C or outage")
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
        foreach (string arg in new[] { "--shell", "--file-root", root.FullName, "127.0.0.1", port.ToString(), "test-window-resolution" })
            start.ArgumentList.Add(arg);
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
            link.Tcp = await proxy.Connected(1, ct);
            var results = new List<object>();
            lock (_gate) _samples.Clear();
            double begin = _clock.Elapsed.TotalMilliseconds;
            foreach (var (phase, seconds) in new[] { ("baseline", 12), ("impaired", 45), ("recovery", 42) })
            {
                var before = link.Evidence();
                link.SetImpaired(phase == "impaired");
                if (await Task.WhenAny(running, Task.Delay(seconds * 1000, ct)) == running)
                    throw new IOException("Unexpected Viewer disconnect");
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    double end = _clock.Elapsed.TotalMilliseconds;
                    results.Add(new { viewerVariant, networkProfile, phase, begin, end, before,
                        after = link.Evidence(), samples = _samples.ToArray() });
                    begin = end;
                    _samples.Clear();
                }
            }
            foreach (var result in results)
                Console.WriteLine("weak_phase " + JsonSerializer.Serialize(result));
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
