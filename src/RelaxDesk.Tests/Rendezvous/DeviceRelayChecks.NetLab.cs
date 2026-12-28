#if WINDOWS
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Media;
using RelaxDesk.Mobile.Media;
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
        deadline.CancelAfter(TimeSpan.FromSeconds(VideoLab.RunSeconds > 16 ? VideoLab.RunSeconds + 28 : 28));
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
            string? profile = Environment.GetEnvironmentVariable("RD_LAB_VIDEO");
            var video = profile == "motion" ? VideoLab.FromEnvironment() : null;
            if (video != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RD_LAB_TABLET")))
            {
                await MeasureTablet(video);
                return;
            }
            bool lowRate = profile == "low";
            bool automatic = profile == "auto";
            bool opus = automatic || profile == "fixed";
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
                    ReorderBudget = video?.Budget,
                    AdaptiveReorder = video?.Adaptive == true,
                    RequestPredictionRepair = video?.Parity == true,
                    RequestStripedRepair = video?.Striped == true,
                    PredictionRepaired = video is null ? null : video.Repaired,
                    TestVideoReceive = video is { Delay: > 0 } ? video.Impair : null,
                    OpenIceVideo = mode == "P2P" ? preference => LibjuiceIceVideoPath.TryOpen(preference) : null,
                    ConnectQuic = (endpoint, certificate) =>
                    {
                        udp = new NetLabHop.Udp(endpoint);
                        return WindowsQuicDatagrams.Connect(udp.Endpoint, certificate);
                    },
                    RequestQuicFile = quic, RequestQuicControl = quic, RequestQuicAttachments = quic,
                    RequestFileResume = true, RequestDurableUpload = true, RequestKeyFrameRepair = quic,
                    SupportsSystemOpus = opus,
                    RequestVideoScaling = lowRate || automatic,
                    RequestedInitialVideoSettings = video?.Settings ?? (lowRate ? new(5, 144000, 1, 720) : new(10, 512000, 1))
                };
                var connecting = viewer.ConnectWithPassword(direct ? "127.0.0.1" : _route.DeviceId,
                    direct ? ((IPEndPoint)listener.LocalEndpoint).Port : 48200, _fingerprint, _user, _password,
                    (pin, _) => Task.FromResult(pin == _fingerprint), _ct);
                var approvalTask = EventAsync("approval-request");
                if (await Task.WhenAny(connecting, approvalTask) == connecting) await connecting;
                var approval = await approvalTask;
                await SendAsync("APPROVE " + approval.GetProperty("sessionId").GetString());
                _ = video is null ? _process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, _ct) : DrainFixture();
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
                if (video is not null)
                {
                    Console.WriteLine("VIDEO " + await Task.Run(() => video.Measure(viewer, first, _ct), _ct));
                    CheckPath();
                    return;
                }
                if (opus && (viewer.AudioData == null || viewer.SystemAudioOpusBitrate == 0))
                    throw new IOException("Expected a negotiated Opus audio stream");
                Console.WriteLine($"profile={profile ?? "legacy"} audio_bps={viewer.SystemAudioOpusBitrate}");
                var timer = Stopwatch.StartNew();
                long mediaBytes = 0;
                var desired = new AndroidVideoPreferences(10, 512000, Automatic: true);
                Packet? change = null;
                var settings = automatic ? new AndroidVideoSettings(viewer.VideoSettings!, desired,
                    p => change = p, allowScaling: true, negotiatedPreferences: desired) : null;
                settings?.Presented(first);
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
                            settings?.Presented(frame);
                            Interlocked.Add(ref mediaBytes, frame.Data.Length);
                            qos.Delivered(0, frame.Data.Length);
                            Interlocked.Increment(ref frames);
                        }
                    }
                    catch (OperationCanceledException) when (media.IsCancellationRequested) { }
                }
                async Task ReadSound()
                {
                    try
                    {
                        var stream = new OpusAudioStream();
                        while (opus) await stream.Read(viewer.AudioData!, media.Token);
                    }
                    catch (OperationCanceledException) when (media.IsCancellationRequested) { }
                }
                var reading = ReadFrames();
                var sound = ReadSound();
                var queue = new OutgoingControlQueue();
                var waits = new List<double>();
                var rtts = new List<double>();
                long seq = 3;
                int probes = 0;
                async Task Ping()
                {
                    var packet = new Packet("ping-v2", ++seq, QueryVideoQueue: automatic ? true : null);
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
                    // A state update or a late probe pong is not the requested
                    // pong. Keep the original deadline across unrelated reads.
                    Task? deadline = !viewer.ControlUsesQuic && qos.TcpProbeDelay is { } timeout
                        ? Task.Delay(timeout, _ct) : null;
                    while (true)
                    {
                        var pending = viewer.ReadControl(_ct);
                        if (deadline != null && await Task.WhenAny(pending, deadline) != pending && !pending.IsCompleted)
                        {
                            await viewer.WriteControl(new Packet("ping-v2", ++seq), _ct);
                            probes++;
                            deadline = null;
                        }
                        var response = await pending;
                        if (settings != null && VideoSettingsProtocol.IsState(response.Kind))
                        {
                            settings.Receive(response);
                            Console.WriteLine($"quality_ack fps={settings.Current.FramesPerSecond} bps={settings.Current.Bitrate} generation={settings.Current.Generation}");
                        }
                        if (response.Kind == "pong-v2" && response.Sequence == packet.Sequence)
                        {
                            viewer.ObserveControlPong(response);
                            break;
                        }
                    }
                    rtts.Add(clock.Elapsed.TotalMilliseconds);
                    qos.ObserveControl(waits[^1], queue.Depth, rtts[^1]);
                    if (settings != null)
                    {
                        settings.Observe(new ConnectionQualitySample(timer.Elapsed.TotalSeconds, rtts[^1],
                            Volatile.Read(ref frames), Interlocked.Read(ref mediaBytes), 0, viewer.VideoTransportRevision,
                            viewer.HostVideoQueue, viewer.ReadVideoNetworkStatistics()?.HostSend,
                            UsesDatagramVideo: quic, Relay: mode == "Relay"));
                        if (change is { } request)
                        {
                            change = null;
                            settings.BindRequestSequence(++seq);
                            await viewer.WriteControl(request with { Sequence = seq }, _ct);
                        }
                    }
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
                await Task.WhenAll(reading, sound);
                if (frames <= before || waits.Count == 0) throw new IOException("Missing media or control samples during upload");
                if (!(await File.ReadAllBytesAsync(Path.Combine(_root, "netlab.bin"), _ct)).SequenceEqual(bytes))
                    throw new IOException("File mismatch");
                Console.WriteLine(FormattableString.Invariant(
                    $"path={expected} repair={viewer.KeyFrameRepair} uploaded={bytes.Length} frames={frames-before} probes={probes} samples={waits.Count} queue_p95={P95(waits):F3} idle_p95={baseline:F2} loaded_p95={P95(rtts):F2} extra={P95(rtts)-baseline:F2} file_Mbps={bytes.Length * 8e-6 / time.Elapsed.TotalSeconds:F3}"));
            }
            finally { udp?.Dispose(); }
        }
    }
}
#endif
