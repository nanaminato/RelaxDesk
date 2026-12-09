using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Smoke.Support;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Smoke.Network;

internal static class QuicAdaptiveQualitySmoke
{
    private const int FpsCeiling = 30, BitrateCeiling = 8_000_000;
    private static readonly TimeSpan[] Durations = [TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(42)];
    private static readonly string[] Phases = ["baseline", "impaired", "recovery"];

    private sealed class MediaLink(NetworkImpairmentRelay.SharedBudget budget, TimeSpan delay, double lossProbability) : IAsyncDisposable
    {
        private readonly List<UdpLossRelay> _udp = [];
        private bool _impaired, _disposed;
        public NetworkImpairmentRelay.Link? Tcp { get; set; }

        public IPEndPoint RouteUdp(IPEndPoint endpoint)
        {
            lock (_udp)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var relay = new UdpLossRelay(endpoint, queueDownstream: true);
                if (_impaired) relay.ConfigureDownstream(delay, lossProbability, budget);
                _udp.Add(relay);
                return relay.Endpoint;
            }
        }

        public void SetImpaired(bool value)
        {
            lock (_udp)
            {
                _impaired = value;
                foreach (var relay in _udp)
                {
                    if (value) relay.ConfigureDownstream(delay, lossProbability, budget);
                    else relay.ConfigureDownstream(TimeSpan.Zero);
                }
            }
            Tcp?.ShareDownstream(value ? budget : null);
        }

        public (long UdpBytes, long TcpBytes, long Drops, long Overflow) Read()
        {
            lock (_udp) return (_udp.Sum(relay => relay.DownstreamBytes), Tcp?.DownstreamBytes ?? 0,
                _udp.Sum(relay => (long)relay.Dropped), _udp.Sum(relay => (long)relay.DelayQueueDrops));
        }

        public async ValueTask DisposeAsync()
        {
            UdpLossRelay[] relays;
            lock (_udp)
            {
                _disposed = true;
                relays = _udp.ToArray();
            }
            foreach (var relay in relays) await relay.DisposeAsync();
        }
    }

    public static async Task Run(string application, string profile, string mode, bool useHostRtt, bool auto)
    {
        var (bitsPerSecond, delayMs, lossProbability) = profile switch
        {
            "A" => (4_000_000, 30, .005),
            "B" => (2_000_000, 60, .02),
            "C" => (800_000, 100, .05),
            _ => throw new ArgumentException("Expected weak network profile A, B or C", nameof(profile))
        };
        AutomaticQualityPreference preference = mode switch
        {
            "fixed" or "smoothness" => AutomaticQualityPreference.Smoothness,
            "bandwidth" => AutomaticQualityPreference.Bandwidth,
            _ => throw new ArgumentException("Expected fixed, smoothness or bandwidth", nameof(mode))
        };
        bool adaptive = mode != "fixed";
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var host = Process.Start(ChildProcess.Create(application, "127.0.0.1", port.ToString(), "test-window-resolution"))
                         ?? throw new IOException("Host launch failed");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(125));
        var ct = deadline.Token;
        using var budget = new NetworkImpairmentRelay.SharedBudget(bitsPerSecond / 8);
        // Auto binds its TCP media standby immediately after control, before other attachments.
        await using var tcpRelay = auto ? new NetworkImpairmentRelay(port, connections: 5) : null;
        await using var link = new MediaLink(budget, TimeSpan.FromMilliseconds(delayMs), lossProbability);
        using var client = new SessionClient
        {
            Network = auto ? NetworkMode.Auto : NetworkMode.Udp,
            RequestQuicRecovery = auto,
            RequestVideoScaling = true,
            RequestPointerSync = true,
            RequestEncoderStatus = true,
            RequestedInitialVideoSettings = AutomaticVideoQuality.Initial(FpsCeiling, BitrateCeiling, 1, true, preference),
            ConnectQuic = (endpoint, certificate) => WindowsQuicDatagrams.Connect(link.RouteUdp(endpoint), certificate)
        };
        Task<string>? hostLog = null;
        try
        {
            for (int i = 0; i < 3; i++)
                if (await host.StandardOutput.ReadLineAsync(ct) is null)
                    throw new IOException("Host exited before advertising the fixture");
            var connecting = client.ConnectByApproval("127.0.0.1", tcpRelay?.Port ?? port, ct);
            if (!(await host.StandardOutput.ReadLineAsync(ct) ?? "").Contains("APPROVE", StringComparison.Ordinal))
                throw new IOException("Host approval prompt missing");
            await host.StandardInput.WriteLineAsync("APPROVE");
            await host.StandardInput.FlushAsync(ct);
            hostLog = host.StandardOutput.ReadToEndAsync(ct);
            await connecting;
            if (client.Video.TransportName != "UDP" || !client.SupportsVideoScaling || client.VideoSettings is null ||
                client.SupportsQuicRecovery != auto)
                throw new IOException("Expected a QUIC video connection with negotiated scaling");
            if (tcpRelay is not null) link.Tcp = await tcpRelay.Connected(1, ct);

            var settings = new ViewerVideoSettings(client.VideoSettings, initialLimits: client.VideoLimits, allowScaling: true);
            var quality = new AutomaticVideoQuality(preference);
            Console.WriteLine(JsonSerializer.Serialize(new { profile, mode, rttSource = useHostRtt ? "host-quic" : "control",
                network = auto ? "auto" : "udp", bitsPerSecond, delayMs, lossProbability, initial = settings.Current }));
            await Measure(client, link, settings, quality, adaptive, useHostRtt, auto, expectFailover: auto && profile == "C", ct);
            client.Dispose();
            await host.WaitForExitAsync(ct);
            var log = await hostLog;
            if (host.ExitCode != 0 || !log.Contains("session_cleanup native_live_resources=0", StringComparison.Ordinal))
                throw new IOException("Host failed to clean up the weak network session");
            Console.WriteLine("PASS live weak-network phases with authenticated TLS control and clean Host shutdown. Timing ends at receipt or keyframe decode.");
        }
        finally
        {
            client.Dispose();
            if (!host.HasExited) { host.Kill(true); await host.WaitForExitAsync(); }
        }
    }

    private static async Task Measure(SessionClient client, MediaLink link, ViewerVideoSettings settings,
        AutomaticVideoQuality quality, bool adaptive, bool useHostRtt, bool auto, bool expectFailover, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        var phaseClock = Stopwatch.StartNew();
        var metrics = new PipelineMetrics();
        var media = client.Video.Read(ct);
        var controlStream = client.Control;
        var control = SessionControl.Read(controlStream, ct);
        var noProbe = Task.Delay(Timeout.Infinite, ct);
        Task<Packet>? probe = null;
        var tick = Task.Delay(TimeSpan.FromSeconds(1), ct);
        long frames = 0, bytes = 0, udpFrames = 0, tcpFrames = 0, lastFrameSequence = 0;
        long previousFrameAt = 0, sequence = 0, ping = 0, pingAt = 0;
        var startingWire = link.Read();
        long startingHostDrops = 0, startingBackpressure = 0;
        int phase = 0, pongs = 0, decodedGeneration = 0, decodedRevision = 0;
        bool usedStandby = false;
        int keyRequested = 0;
        long nextKeyRequest = 0;
        VideoEncoderStatus? encoder = null;
        client.MissingVideoTailDetected = () => Interlocked.Exchange(ref keyRequested, 1);
        while (true)
        {
            await Task.WhenAny(control, media, tick, (Task?)probe ?? noProbe);
            ct.ThrowIfCancellationRequested();
            if (control.IsCompleted)
            {
                var packet = await control;
                if (VideoSettingsProtocol.IsState(packet.Kind))
                {
                    if (settings.Receive(packet)) Interlocked.Exchange(ref keyRequested, 1);
                }
                else if (auto && packet.Kind == QuicRecoveryProtocol.OfferKind && probe is null)
                    probe = client.ProbeQuicRecovery(packet, ct);
                else switch (packet.Kind)
                {
                    case "pong-v2" when ping != 0 && packet.Sequence == ping:
                    {
                        client.ObserveControlPong(packet);
                        double rtt = Stopwatch.GetElapsedTime(pingAt).TotalMilliseconds;
                        metrics.Add("control_rtt", rtt);
                        ping = 0;
                        pongs++;
                        var network = client.ReadVideoNetworkStatistics();
                        var hostQueue = client.HostVideoQueue;
                        if (hostQueue is not null) metrics.Add("host_queue_depth", hostQueue.Depth);
                        if (network?.Quic is { RttMicroseconds: > 0 } path)
                            metrics.Add("quic_rtt", path.RttMicroseconds / 1000d);
                        double? hostRtt = network?.HostSend?.RttMicroseconds / 1000d;
                        if (hostRtt is double measured) metrics.Add("host_quic_rtt", measured);
                        double qualityRtt = useHostRtt ? hostRtt ?? rtt : rtt;
                        if (adaptive && settings.Ready && quality.Observe(new(total.Elapsed.TotalSeconds, qualityRtt, frames, bytes, 0,
                                    client.VideoTransportRevision, hostQueue, network?.HostSend, UsesDatagramVideo: network is not null),
                                settings.Current, FpsCeiling, BitrateCeiling, allowScaling: true) is { } target)
                        {
                            var requested = settings.Request(target.FramesPerSecond, target.Bitrate, target.MaximumHeight);
                            settings.BindRequestSequence(++sequence);
                            await Wire.Write(client.Control, new(VideoSettingsProtocol.RequestKind, sequence,
                                VideoVersion: VideoSettingsProtocol.Version, VideoSettings: requested), ct);
                            Console.WriteLine(JsonSerializer.Serialize(new { phase = Phases[phase], seconds = total.Elapsed.TotalSeconds, requested, hostQueue }));
                        }

                        break;
                    }
                    case VideoEncoderStatusProtocol.Kind when VideoEncoderStatusProtocol.Valid(packet):
                        encoder = packet.EncoderStatus;
                        break;
                    default:
                    {
                        if (packet.Kind is not ("component-unavailable-v5" or PointerProtocol.UpdateKind))
                            throw new IOException("Unexpected control reply during QUIC quality measurement");
                        break;
                    }
                }
                control = SessionControl.Read(client.Control, ct);
            }
            if (probe?.IsCompleted == true)
            {
                var result = await probe;
                probe = null;
                await Wire.Write(client.Control, result, ct);
                Console.WriteLine(JsonSerializer.Serialize(new { phase = Phases[phase], seconds = total.Elapsed.TotalSeconds,
                    recoveryAttempt = result.Sequence, datagramBudget = result.Width }));
            }
            if (media.IsCompleted)
            {
                var frame = await media;
                string transport = client.Video.TransportName;
                int revision = client.VideoTransportRevision;
                if (frame.Codec != MediaCodec.H264 || frame.Data.Length == 0 || frame.Sequence <= lastFrameSequence ||
                    !auto && transport != "UDP")
                    throw new IOException($"Unexpected media in {Phases[phase]}: {transport}, {frame.Codec}, sequence {frame.Sequence} after {lastFrameSequence}, revision {revision}");
                lastFrameSequence = frame.Sequence;
                if (transport == "UDP") udpFrames++;
                else tcpFrames++;
                int length = MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length;
                frames++;
                bytes += length;
                metrics.Frame(length);
                long now = Stopwatch.GetTimestamp();
                if (previousFrameAt != 0) metrics.Add("receive_interval", Stopwatch.GetElapsedTime(previousFrameAt, now).TotalMilliseconds);
                previousFrameAt = now;
                if (settings.Accept(frame) && (frame.VideoGeneration > decodedGeneration || revision != decodedRevision))
                {
                    if (frame.KeyFrame)
                    {
                        using var decoder = new MediaDecoder(() => { }, preferHardware: false);
                        if (decoder.Decode(frame) is null) throw new IOException("New video generation keyframe did not decode");
                        settings.Presented(frame);
                        decodedGeneration = frame.VideoGeneration;
                        decodedRevision = revision;
                        usedStandby |= transport == "TCP/TLS";
                        Console.WriteLine(JsonSerializer.Serialize(new { phase = Phases[phase], seconds = total.Elapsed.TotalSeconds,
                            decodedSettings = settings.Current, frame.Width, frame.Height, transport, revision, fallback = client.VideoFallback }));
                    }
                    else Interlocked.Exchange(ref keyRequested, 1);
                }
                media = client.Video.Read(ct);
            }
            if (!tick.IsCompleted) continue;
            if (phaseClock.Elapsed >= Durations[phase])
            {
                var snapshot = metrics.Snapshot(0, 0);
                var wire = link.Read();
                long hostDrops = client.HostVideoQueue?.Dropped ?? 0;
                long hostBackpressure = client.HostVideoQueue?.BackpressureMilliseconds ?? 0;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    phase = Phases[phase], snapshot.ElapsedSeconds, receivedFrames = snapshot.Frames, applicationBytes = snapshot.ApplicationBytes,
                    udpFrames, tcpFrames, udpPayloadBytes = wire.UdpBytes - startingWire.UdpBytes,
                    tcpMediaBytes = wire.TcpBytes - startingWire.TcpBytes, injectedDrops = wire.Drops - startingWire.Drops,
                    queueDrops = wire.Overflow - startingWire.Overflow, hostQueueDrops = hostDrops - startingHostDrops,
                    hostBackpressureMilliseconds = hostBackpressure - startingBackpressure,
                    pongs, decodedGeneration, settings.Current,
                    encoder = encoder?.VideoGeneration == decodedGeneration ? encoder : null, snapshot.Stages
                }));
                if (snapshot.Frames == 0 || pongs == 0) throw new IOException($"No advancing media or live control in {Phases[phase]}");
                if (phase == 1 && wire.Drops == startingWire.Drops) throw new IOException("The configured loss profile did not drop any packets");
                if (++phase == Phases.Length) break;
                link.SetImpaired(phase == 1);
                metrics = new();
                previousFrameAt = 0;
                pongs = 0;
                udpFrames = tcpFrames = 0;
                startingWire = wire;
                startingHostDrops = hostDrops;
                startingBackpressure = hostBackpressure;
                phaseClock.Restart();
            }
            if (ping == 0)
            {
                pingAt = Stopwatch.GetTimestamp();
                ping = ++sequence;
                await Wire.Write(client.Control, new("ping-v2", ping, QueryVideoQueue: true), ct);
            }
            if (Stopwatch.GetTimestamp() >= nextKeyRequest && Interlocked.Exchange(ref keyRequested, 0) != 0)
            {
                await Wire.Write(client.Control, new("keyframe-v2", ++sequence), ct);
                nextKeyRequest = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            }
            tick = Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        if (expectFailover && !usedStandby) throw new IOException("The C profile did not produce a decodable TCP fallback");
        if (auto && (!ReferenceEquals(controlStream, client.Control) ||
                     usedStandby && (client.Video.TransportName != "UDP" || decodedRevision != client.VideoTransportRevision)))
            throw new IOException("Auto did not restore a decodable QUIC path on the original control stream");
    }
}