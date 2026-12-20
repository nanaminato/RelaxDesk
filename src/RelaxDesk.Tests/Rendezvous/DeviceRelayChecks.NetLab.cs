#if WINDOWS
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Tests.Rendezvous;

internal static partial class DeviceRelayChecks
{
    internal static string? NetLabPath { get; set; }

    public static async Task RunNetLab(string hostPath, string folder, DeviceDirectorySettings settings,
        Func<SocketsHttpHandler> handler, HttpClient wire, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(28));
        using var sockets = new HttpMessageInvoker(handler());
        using var directory = new DeviceDirectoryClient(settings.Origin, settings.ServerId, handler());
        await using var harness = await RealHostHarness.StartAsync(hostPath, folder, settings, handler, sockets,
            wire, directory, deadline.Token, null, false);
        try { await harness.MeasurePath(NetLabPath!); }
        finally { await deadline.CancelAsync(); }
    }

    private sealed partial class RealHostHarness
    {
        public async Task MeasurePath(string mode)
        {
            bool lowRate = Environment.GetEnvironmentVariable("RD_LAB_VIDEO") == "low";
            bool direct = mode.StartsWith("Direct", StringComparison.Ordinal);
            bool quic = mode is "DirectQuic" or "P2P";
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            if (direct) _ = NetLabHop.Proxy(listener, _endpoint, _ct);
            SocketsHttpHandler ViaGateway()
            {
                var handler = _handler();
                handler.ConnectCallback = (context, _) =>
                    NetLabHop.ViaGateway(new(IPAddress.Parse(context.DnsEndPoint.Host), context.DnsEndPoint.Port), _ct);
                return handler;
            }
            using var sockets = new HttpMessageInvoker(ViaGateway());
            using var transport = direct ? null : new DeviceRelayTransport(_route, ViaGateway(), sockets);
            NetLabHop.Udp? udp = null;
            try
            {
                using var viewer = new SessionClient
                {
                    Transport = transport,
                    Network = quic ? NetworkMode.Auto : NetworkMode.Tcp,
                    OpenDeviceKey = () => ECDsa.Create(_viewerKey.ExportParameters(true)),
                    RequestDirectTcp = false,
                    OpenIceVideo = mode == "P2P" ? () => LibjuiceIceVideoPath.TryOpen() : null,
                    ConnectQuic = (endpoint, certificate) =>
                    {
                        udp = new NetLabHop.Udp(endpoint);
                        return WindowsQuicDatagrams.Connect(udp.Endpoint, certificate);
                    },
                    RequestQuicFile = quic, RequestQuicControl = quic, RequestQuicAttachments = quic,
                    RequestFileResume = true, RequestDurableUpload = true, RequestKeyFrameRepair = quic,
                    RequestVideoScaling = lowRate,
                    RequestedInitialVideoSettings = lowRate ? new(5, 144000, 1, 720) : new(10, 512000, 1)
                };
                var connecting = viewer.ConnectWithPassword(direct ? "127.0.0.1" : _route.DeviceId,
                    direct ? ((IPEndPoint)listener.LocalEndpoint).Port : 48200, _fingerprint, _user, _password,
                    (pin, _) => Task.FromResult(pin == _fingerprint), _ct);
                var approvalTask = EventAsync("approval-request");
                if (await Task.WhenAny(connecting, approvalTask) == connecting) await connecting;
                var approval = await approvalTask;
                await SendAsync("APPROVE " + approval.GetProperty("sessionId").GetString());
                _ = _process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, _ct);
                await connecting;
                var expected = mode switch
                {
                    "Direct" => SessionPath.DirectTcp,
                    "DirectQuic" => SessionPath.DirectQuic,
                    "P2P" => SessionPath.PeerQuic,
                    _ => SessionPath.Relay
                };
                void CheckPath()
                {
                    var paths = viewer.ReadSessionPaths();
                    if (paths != new SessionPaths(expected, expected) || viewer.FilePath != expected || !viewer.SupportsDurableUpload)
                        throw new IOException($"Unexpected path {paths} file={viewer.FilePath} durable={viewer.SupportsDurableUpload} fallback={viewer.VideoFallback}");
                }
                CheckPath();
                Console.WriteLine($"Connected {expected} repair={viewer.KeyFrameRepair}");
                var first = await viewer.Video.Read(_ct);
                Console.WriteLine($"video={(lowRate ? "low" : "standard")} codec={first.Codec} size={first.Width}x{first.Height}");
                await viewer.WriteControl(new Packet("display-ready-v2", 1, DisplayGeneration: first.DisplayGeneration), _ct);
                var qos = new BandwidthCoordinator();
                qos.SetPath(true, true, mode == "Relay");
                int frames = 0;
                using var media = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                async Task ReadFrames()
                {
                    try
                    {
                        while (true)
                        {
                            var frame = await viewer.Video.Read(media.Token);
                            qos.Delivered(0, frame.Data.Length);
                            Interlocked.Increment(ref frames);
                        }
                    }
                    catch (OperationCanceledException) when (media.IsCancellationRequested) { }
                }
                var reading = ReadFrames();
                var queue = new OutgoingControlQueue();
                var waits = new List<double>();
                var rtts = new List<double>();
                long seq = 3;
                async Task Ping()
                {
                    var packet = new Packet("ping-v2", ++seq);
                    await using var reader = queue.ReadAllAsync(_ct).GetAsyncEnumerator();
                    var next = reader.MoveNextAsync();
                    var queuedAt = Stopwatch.GetTimestamp();
                    if (!queue.TryWrite(packet) || !await next) throw new IOException("Control queue closed");
                    var clock = Stopwatch.StartNew();
                    await qos.Send(SendPriority.Control, 64, () =>
                    {
                        waits.Add(Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
                        return viewer.WriteControl(packet, _ct);
                    }, _ct);
                    while (true)
                    {
                        var response = await viewer.ReadControl(_ct);
                        if (response.Kind == "pong-v2" && response.Sequence == seq) break;
                    }
                    rtts.Add(clock.Elapsed.TotalMilliseconds);
                    qos.ObserveControl(waits[^1], queue.Depth, rtts[^1]);
                    await Task.Delay(15, _ct);
                }
                static double P95(List<double> data) => data.Order().ElementAt((int)Math.Ceiling(data.Count * .95) - 1);
                for (int i = 0; i < 24; i++) await Ping();
                var baseline = P95(rtts);
                Console.WriteLine($"Idle {baseline:F2}ms");
                waits.Clear();
                rtts.Clear();
                await using var files = new FileTransferClient(viewer.Data!, _ct, supportsResume: true, supportsDurableUpload: true)
                    { Bandwidth = qos };
                int kib = Environment.GetEnvironmentVariable("RD_LAB_RATE") is "1" or "2" ? 256 : 1024;
                var bytes = RandomNumberGenerator.GetBytes(kib * 1024);
                using var source = new MemoryStream(bytes);
                var ticket = new DurableUpload(Guid.NewGuid(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                    Convert.ToHexString(SHA256.HashData(bytes)));
                var time = Stopwatch.StartNew();
                async Task Upload()
                {
                    await files.Upload("netlab.bin", source, false, _ct, durable: ticket);
                    time.Stop();
                }
                int before = frames;
                var upload = Upload();
                while (!upload.IsCompleted)
                {
                    await Ping();
                    if (waits.Count % 64 == 0) Console.WriteLine($"sent={files.UploadedBytes} budget={qos.Snapshot.Budget} frames={frames}");
                }
                await upload;
                CheckPath();
                await media.CancelAsync();
                await reading;
                if (frames <= before || waits.Count == 0) throw new IOException("Missing media or control samples during upload");
                if (!(await File.ReadAllBytesAsync(Path.Combine(_root, "netlab.bin"), _ct)).SequenceEqual(bytes))
                    throw new IOException("File mismatch");
                Console.WriteLine(FormattableString.Invariant(
                    $"path={expected} repair={viewer.KeyFrameRepair} uploaded={bytes.Length} frames={frames-before} samples={waits.Count} queue_p95={P95(waits):F3} idle_p95={baseline:F2} loaded_p95={P95(rtts):F2} extra={P95(rtts)-baseline:F2} file_Mbps={bytes.Length * 8e-6 / time.Elapsed.TotalSeconds:F3}"));
            }
            finally { udp?.Dispose(); }
        }
    }
}
#endif
