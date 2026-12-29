using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

internal static partial class DeviceRelayChecks
{
    private sealed partial class RealHostHarness
    {
        private sealed class EmptyIce(AddressFamilyPreference preference) : IIceVideoPath
        {
            public AddressFamilyPreference Preference => preference;
            public IPEndPoint LocalProxy => throw new IOException("No ICE route");
            public Task<string?> Gather(CancellationToken cancellation) => Task.FromResult<string?>(null);
            public Task<bool> Nominate(string description, CancellationToken cancellation) =>
                throw new IOException("Empty ICE description attempted nomination");
            public void Dispose() { }
        }

        private class DatagramOnly(IQuicDatagrams inner) : IQuicDatagrams
        {
            public Task<int> WaitForBudget(CancellationToken token) => inner.WaitForBudget(token);
            public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken token) => inner.SendAsync(data, token);
            public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => inner.ReceiveAsync(token);
            public void Dispose() => inner.Dispose();
        }

        private sealed class BindingTimeout(IQuicDatagrams inner) : DatagramOnly(inner), IQuicReliableStreams
        {
            public void EnableReliableStreams() { }
            public async ValueTask<Stream> OpenReliableStream(CancellationToken cancellation, ushort? priority = null)
            {
                await Task.Delay(Timeout.Infinite, cancellation);
                throw new IOException();
            }
            public ValueTask<Stream> AcceptReliableStream(CancellationToken cancellation, ushort? priority = null) =>
                throw new InvalidOperationException();
        }

        private async Task RunPathScenarioAsync(string scenario)
        {
#if WINDOWS
            if (AndroidPathTransport > 0)
            {
                await MeasureAndroidPathAsync(scenario);
                await StopAndVerifyProcessAsync();
                return;
            }
#endif
            bool baseline = scenario == "baseline";
            string[] cases = scenario is "baseline" or "sample" ? ["cold", "hot", "stale", "relay", "reconnect"] : [scenario];
            foreach (string name in cases)
            {
                await MeasurePathAsync(name, "Windows", baseline);
                if (cases.Length == 1) await MeasurePathAsync(name, "Android", baseline);
            }
            await StopAndVerifyProcessAsync();
        }

        private async Task MeasurePathAsync(string name, string platform, bool baseline)
        {
            bool reconnect = name is not ("cold" or "hot" or "stale" or "relay");
            bool ice = name is "ice" or "no-ice" || baseline && name == "reconnect";
            bool recover = reconnect && name is not ("no-quic" or "explicit" or "wrong-pin");
            bool control = name is "control" or "timeout" or "refused" or "ice";
            bool expectControl = name == "control";
            bool expectVideo = recover && name is not ("refused" or "blocked" or "no-ice");
            bool relayed = name == "relay" || ice || baseline && name is "stale" or "reconnect";
            var profile = Guid.NewGuid();
            var cache = new ApprovedDirectPathCache(TimeProvider.System, allowLoopbackForTests: true);
            using var stalled = new TcpListener(IPAddress.Loopback, 0);
            stalled.Start();
            if (name is "hot" or "stale" or "ice" or "wrong-pin")
                cache.Remember(profile, _fingerprint, name == "hot" ? _endpoint : (IPEndPoint)stalled.LocalEndpoint, 0);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(13));
            var token = deadline.Token;
            using var transport = new DeviceRelayTransport(_route, _handler(), _sockets);
            using var wrong = name == "wrong-pin" ? SessionCertificate.Create() : null;
            async Task PresentWrongCertificate()
            {
                if (wrong is null) return;
                using var socket = await stalled.AcceptTcpClientAsync(token);
                using var stream = new System.Net.Security.SslStream(socket.GetStream());
                try { await stream.AuthenticateAsServerAsync(new() { ServerCertificate = wrong }, token); }
                catch (Exception error) when (error is IOException or AuthenticationException) { }
            }
            int keys = 0, probes = 0;
            var key = _viewerKey.ExportParameters(true);
            using var client = new SessionClient
            {
                ClientPlatform = platform, Network = NetworkMode.Tcp, Transport = transport,
                PathPreference = name == "relay" ? ConnectionPathPreference.RelayOnly : ConnectionPathPreference.Automatic,
                DeviceProfileId = profile, DirectPathCache = cache, AllowLoopbackDirectCandidatesForTests = !ice,
                OpenDeviceKey = () => { Interlocked.Increment(ref keys); return ECDsa.Create(key); },
                RecoverDirectQuicAfterTcpReconnect = recover && !baseline,
                RecoverIceAfterTcpReconnect = recover, RequestQuicRecovery = recover,
                RequestQuicControl = control, RequestControlFallback = true,
                OpenIceVideo = _ => throw new IOException("TCP opened initial ICE"),
                OpenRecoveryIceVideo = (_, _) => ice ? _ice!.Open() : throw new IOException("Unexpected ICE"),
                ConnectQuic = !recover ? null : (endpoint, certificate) =>
                {
                    probes++;
                    if (name == "blocked") throw new IOException("Injected UDP outage");
                    var quic = _ice!.Connect(endpoint, certificate);
                    return name switch
                    {
                        "datagrams" => new DatagramOnly(quic),
                        "timeout" => new BindingTimeout(quic),
                        _ => quic
                    };
                }
            };
            var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
            client.ConnectionStepChanged += step =>
            {
                if (step.StartsWith("route ", StringComparison.Ordinal)) log.Enqueue(step);
            };
            client.IceRecoveryDiagnostic += log.Enqueue;
            var serving = PresentWrongCertificate();
            long start = Stopwatch.GetTimestamp();
            await client.ConnectWithPassword(_route.DeviceId, 48200, _fingerprint, _user, _password,
                (_, _) => throw new IOException("Unexpected trust request"), token, reconnectOnly: reconnect);
            await serving;
            if (wrong is not null && (!log.Any(s => s.Contains("state=fingerprint_rejected")) ||
                cache.Find(profile, _fingerprint)?.Port != _endpoint.Port))
                throw new IOException("Rejected cached certificate prevented a trusted replacement");
            if (client.ReadConfirmedPaths() is not null || probes != 0 ||
                client.SupportsQuicRecovery != (recover && name is not ("refused" or "no-ice")) ||
                relayed != (client.DirectControlEndpoint is null) || !relayed && client.RelayMediaOrigin is not null)
                throw new IOException($"Wrong initial route or offer {name}: {string.Join(" | ", log)}");
            var frame = await client.Video.Read(token);
            client.ConfirmVideoPath(frame);
            double first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var initial = client.ReadConfirmedPaths();
            var tcp = relayed ? SessionPath.Relay : SessionPath.DirectTcp;
            if (initial?.Video != tcp || initial?.Control != tcp || keys != (name is "hot" or "relay" || baseline && relayed ? 1 : 2))
                throw new IOException($"Unconfirmed TCP or unexpected query count {name} keys={keys} paths={initial}");
            if (!baseline && !ice && keys == 2 &&
                !log.Any(s => s.Contains("query stage=authorization")))
                throw new IOException("Missing device authorization diagnostics");
            await client.WriteControl(new("display-ready-v2", 1, DisplayGeneration: frame.DisplayGeneration), token);
            if (!baseline && (!log.Any(s => s.Contains("recovery_offer reason=") && s.Contains($"direct={recover && !ice} ice={ice} relay=False control={control && !ice} initial_network=none initial_ice=False")) ||
                !log.Any(s => s.Contains($"recovery_approval direct={recover && !ice && name != "refused"} ice={ice && name != "no-ice"} relay=False control={control && !ice && name != "refused"}"))))
                throw new IOException($"Incorrect recovery negotiation: {string.Join(" | ", log)}");

            var final = await RelayPathProbe.Exercise(client, frame, name, tcp, ice, expectControl, expectVideo, log, token);
            if (reconnect && !baseline)
                foreach (string message in log.Where(s => s.StartsWith("route recovery_", StringComparison.Ordinal) ||
                    s.Contains("result=committed") || s.Contains("route confirmed")))
                    Console.WriteLine($"{platform} {message}");
            if (probes != (client.SupportsQuicRecovery ? 1 : 0)) throw new IOException("Overlapping probes");
            client.Dispose();
            await EventAsync("session-ended", rejectApproval: true);
            await EventAsync("listening", rejectApproval: true);
            if (_inputCount != 1) throw new IOException($"Input count {_inputCount}");
            _inputCount = 0;
            Console.WriteLine(FormattableString.Invariant($"PATH case={name} client={platform} queries={keys - 1} first_ms={first:F2} control={initial.Value.Control} video={initial.Value.Video} final_control={final.Control} final_video={final.Video} probes={probes}"));
        }

        private sealed class PrimarySessionState
        {
            public long ApprovedAt, FirstFrameAt;
            public double? UpgradeMs, FallbackMs, DirectToRelayMs, RelayToUpgradeMs, FirstFrameToDirectControlMs;
            public long? RelayVideoBytesAtUpgrade, RelayVideoBytesDuringUpgrade;
            public string? ViewerFallbackReason, HostFallbackReason;
            public ClipboardFiles? ClipboardOfferBeforeSoak;
            public long FirstPing = 3;
            public long IceProbePing = 4;
            public Packet? Upgrade;
            public Task<Packet>? MigrationRead;
            public NetworkMode ReplacementNetwork = NetworkMode.Tcp;
        }

        private async Task RunPrimarySessionScenariosAsync()
        {
            var changed = _route with { HostFingerprint = new string(_fingerprint[0] == 'A' ? 'B' : 'A', 64) };
            using (var wrongTransport = new DeviceRelayTransport(changed, _handler(), _sockets))
            using (var rejected = new SessionClient { Transport = wrongTransport, OpenDeviceKey = () => ECDsa.Create(_viewerKey.ExportParameters(true)) })
            {
                try
                {
                    await rejected.ConnectWithPassword(_route.DeviceId, 48200, "", _user, _password,
                        (presented, _) => Task.FromResult(changed.MatchesFingerprint(presented)), _ct);
                    throw new InvalidOperationException("A substituted inner Host fingerprint was accepted");
                }
                catch (AuthenticationException) { }
            }
            await EventAsync("listening", rejectApproval: true);
            var idleHost = _ice?.MeasureControlTraffic == true ? ReadHostResources() : null;

            using var unavailableStandbySockets = _ice?.StandbyUnavailable == true ? new HttpMessageInvoker(new RejectVideoUpgrade(_handler())) : null;
            using var transport = new DeviceRelayTransport(_route, _lab?.Handler("viewer") ?? _handler(),
                _lab is null ? unavailableStandbySockets ?? _sockets : null,
                measureVideo: _ice is null || _ice.BackgroundRecovery, measureControl: _ice?.MeasureControlTraffic == true,
                delayControlWriteForTests: _delayViewerWrite);
            var candidateClock = new CandidateClock();
            var pathCache = _ice is null && !_relayOnly ? new ApprovedDirectPathCache(candidateClock, allowLoopbackForTests: true) : null;
            var profile = Guid.NewGuid();
            using var stalledDirect = pathCache is not null ? new TcpListener(IPAddress.Loopback, 0) : null;
            stalledDirect?.Start();
            bool tcpReconnect = _ice?.TcpReconnect == true;
            bool expectDirectTcp = !_relayOnly && (_ice is null || _ice.StartWithDirectTcp);
            RelayAttachmentLoss? loss = null;
            string relayDiagnostic = "";
            int probeNumber = 0;
            using var viewer = new SessionClient
            {
                Transport = transport,
                Network = tcpReconnect || SampleMode == "wss" ? NetworkMode.Tcp : NetworkMode.Auto,
                DirectPathCache = pathCache,
                DeviceProfileId = profile,
                // Strict P2P policy must never block the IPv4 Relay when IPv6 ICE yields no candidates.
                AddressPreference = EmptyIceBeforeRelay ? AddressFamilyPreference.IPv6Only : AddressFamilyPreference.PreferIPv6,
                ConnectRelayQuic = AttachmentLoss is null ? RelayQuicConnect : (port, pin) =>
                {
                    var (requests, confirmations) = AttachmentLoss[probeNumber++];
                    return loss = new RelayAttachmentLoss(RelayQuicConnect!(port, pin), requests, confirmations);
                },
                VideoReceiveDiagnostic = RelayQuicConnect is null ? null : message =>
                {
                    if (!message.StartsWith("relay_quic ", StringComparison.Ordinal)) return;
                    relayDiagnostic = message;
                    Console.WriteLine(message);
                },
                PathPreference = RelayQuicConnect is null || EmptyIceBeforeRelay ? ConnectionPathPreference.Automatic : ConnectionPathPreference.RelayOnly,
                RequestQuicRecovery = RelayQuicConnect is not null || _ice is { BackgroundRecovery: true } or { DisableBackgroundIce: true },
                RequestFileRecovery = _ice?.SameSessionFileRecovery == true,
                RequestControlFallback = _ice?.SameSessionControlFallback == true,
                RequestDirectControlMigration = _ice is { MoveControlToDirectTcp: true } or { DropDirectControlBinding: true } or { ExpectLegacyControl: true },
                RecoverIceAfterTcpReconnect = tcpReconnect,
                OpenRecoveryIceVideo = _ice?.OpenRecoveryPath is { } open ? (_, n) => open(n) : tcpReconnect ? (_, _) => _ice!.Open() : null,
                AdditionalDirectEndpoints = stalledDirect is null ? null : [new("127.0.0.1", ((IPEndPoint)stalledDirect.LocalEndpoint).Port)],
                RequestDirectTcp = expectDirectTcp || !_relayOnly && _ice is not ({ ExpectUdp: false } or { BackgroundRecovery: true }),
                AllowLoopbackDirectCandidatesForTests = true,
                OpenDeviceKey = () => ECDsa.Create(_viewerKey.ExportParameters(true)),
                RequestClipboardRecovery = true,
                RequestVideoScaling = _ice is null,
                RequestPointerSync = _ice is null,
                OpenIceVideo = EmptyIceBeforeRelay ? preference => new EmptyIce(preference) : _ice is null ? null : _ => _ice.Open(),
                RequestQuicFile = _ice?.RequestFile == true,
                RequestQuicAttachments = _ice?.RequestFile == true,
                RequestQuicControl = _ice?.RequestControl == true,
                ConnectQuic = _ice?.Connect ?? ((_, _) => throw new IOException("Relay attempted unnegotiated UDP"))
            };

            bool pinConfirmed = false, relaySelected = false, standbyDeclined = false, directControlUnavailable = false;
            var directAttachments = new HashSet<string>(StringComparer.Ordinal);
            var iceDiagnostics = new List<string>();
            if (_ice is { BackgroundRecovery: true } or { InterruptHostProbe: true } or { FailQuicAfterNomination: true })
                viewer.IceRecoveryDiagnostic += iceDiagnostics.Add;
            viewer.ConnectionStepChanged += step =>
            {
                relaySelected |= step == "control-relay-selected";
                standbyDeclined |= step == "media-fallback-unavailable";
                directControlUnavailable |= step == "direct-control-unavailable";
                if (step is "file-direct-selected" or "clipboard-direct-selected" or "audio-direct-selected")
                    directAttachments.Add(step);
            };

            var state = new PrimarySessionState();
#if WINDOWS
            using var sample = SampleMode is null ? null : new RelaySample(SampleMode);
#endif
            var connecting = viewer.ConnectWithPassword(_route.DeviceId, 48200, stalledDirect is null && !tcpReconnect ? "" : _fingerprint, _user, _password, (presented, _) =>
            {
                pinConfirmed = _route.MatchesFingerprint(presented) && presented == _fingerprint;
                return Task.FromResult(pinConfirmed);
            }, _ct, reconnectOnly: tcpReconnect);

            var approval = await EventAsync("approval-request");
            if (connecting.IsCompleted || (stalledDirect is null ? pinConfirmed == tcpReconnect : pinConfirmed || !relaySelected || !stalledDirect.Pending()))
                throw new IOException("Relay session skipped Host approval or selected an unexpected initial path");
            if (pathCache?.Find(profile, _fingerprint) is not null)
                throw new IOException("Unapproved Relay session published a direct path");
            state.ApprovedAt = Stopwatch.GetTimestamp();
            await SendAsync("APPROVE " + approval.GetProperty("sessionId").GetString());
            try { await connecting; }
            catch
            {
                using var report = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    while (await _process.StandardOutput.ReadLineAsync(report.Token) is { } line)
                        if (line.StartsWith("udp_", StringComparison.Ordinal) || line.StartsWith("admission_", StringComparison.Ordinal) ||
                            line.StartsWith("session_", StringComparison.Ordinal) || line.StartsWith("media_transport=", StringComparison.Ordinal))
                            Console.Error.WriteLine(line);
                }
                catch (OperationCanceledException) when (report.IsCancellationRequested) { }
                throw;
            }

            MediaFrame frame;
            try { frame = await viewer.Video.Read(_ct); }
            catch (Exception error) when (_ice?.MoveControlToDirectTcp == true && !_ct.IsCancellationRequested)
            {
                await EventAsync("session-ended");
                throw new IOException($"Host stopped before presenting the first migration fixture frame: {_hostSessionEnd}", error);
            }
            state.FirstFrameAt = Stopwatch.GetTimestamp();
#if WINDOWS
            sample?.Observe(viewer, frame, state.ApprovedAt);
#endif

            bool initialUdp = _ice is { ExpectUdp: true, BackgroundRecovery: false };
            if (frame.Data.Length == 0 || viewer.Video.TransportName != (initialUdp ? "UDP" : "TCP/TLS") || viewer.UsesDirectTcpVideo != expectDirectTcp ||
                viewer.UsesIceVideo != initialUdp || _ice is { ExpectUdp: false, BackgroundRecovery: false, StandbyUnavailable: false,
                    SameSessionFileRecovery: false, MoveControlToDirectTcp: false, DropDirectControlBinding: false,
                    MeasureRelayControlBaseline: false, ExpectLegacyControl: false } && viewer.VideoFallback != "ice-direct-unavailable" ||
                viewer.ControlUsesQuic != (_ice?.ExpectQuicControl == true) || viewer.FileUsesQuic != (_ice?.ExpectQuicFile == true) || viewer.AudioUsesQuic || viewer.ClipboardUsesQuic != (_ice?.ExpectQuicFile == true) ||
                !viewer.Features.SequenceEqual(SessionCapabilities.All))
                throw new IOException($"Unexpected Relay session: video={viewer.Video.TransportName}, fallback={viewer.VideoFallback}, ICE={viewer.UsesIceVideo}, " +
                    $"QUIC control={viewer.ControlUsesQuic}, file={viewer.FileUsesQuic}, audio={viewer.AudioUsesQuic}, clipboard={viewer.ClipboardUsesQuic}, " +
                    $"features={string.Join(',', viewer.Features)}");

            if (_ice?.StandbyUnavailable == true)
            {
                if (!standbyDeclined || viewer.DirectVideoStream is not null ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("Unavailable standby did not preserve the approved direct video path");
                Console.WriteLine("PASS standby Relay unavailable: authenticated direct TCP video continues with the original control connection");
            }
            if (_ice?.MoveControlToDirectTcp == true && viewer.ReadSessionPaths().Control != SessionPath.Relay)
                throw new IOException("Control did not start on Relay");
            if (_ice?.DropDirectControlBinding == true && Volatile.Read(ref directControlUnavailable))
                throw new IOException("First frame waited for the delayed direct control binding");

            await viewer.WriteControl(new Packet("display-ready-v2", 1, DisplayGeneration: frame.DisplayGeneration), _ct);
            if (_ice?.MoveControlToDirectTcp == true)
            {
                await viewer.WriteControl(InputProtocol.Encode(new("key", VirtualKey: 65, ScanCode: 30), 2, frame.DisplayGeneration), _ct);
                await viewer.WriteControl(InputProtocol.Encode(new("button", Button: 1), 3, frame.DisplayGeneration), _ct);
                state.FirstPing = 4;
            }
            else await viewer.WriteControl(InputProtocol.Encode(new("move"), 2, frame.DisplayGeneration), _ct);
            await viewer.WriteControl(new Packet("ping-v2", state.FirstPing), _ct);

            await using var files = new FileTransferClient(viewer.Data!, _ct, maximumBytesPerSecond: 512 * 1024, supportsResume: viewer.SupportsFileResume);
            while (true)
            {
                var packet = await viewer.ReadControl(_ct);
                if (packet.Kind is QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.RelayOfferKind) state.Upgrade = packet;
                if (packet.Kind == "pong-v2") break;
            }
            if (RelayQuicConnect is not null)
            {
                try
                {
#if WINDOWS
                    if (sample is not null) await sample.Measure(viewer, frame, state.Upgrade, state.ApprovedAt, _ct);
                    else
#endif
                        await VerifyRelayVideo(viewer, files, frame, state.Upgrade, () => loss?.Verify(relayDiagnostic));
                }
                catch
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try
                    {
                        while (await _process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                            if (line.StartsWith("session_end ") || line.StartsWith("udp_") || line.StartsWith("relay_quic "))
                                Console.WriteLine(line.Split(" correlation_id=", 2)[0]);
                    }
                    catch (OperationCanceledException) { }
                    throw;
                }
                await viewer.WriteControl(new Packet("ping-v2", 1000), _ct);
                while (await viewer.ReadControl(_ct) is not { Kind: "pong-v2", Sequence: 1000 }) { }
                viewer.Dispose();
                await EventAsync("session-ended");
                if (!_inputReachedHost) throw new IOException("Missing Relay input");
                Console.WriteLine("PASS Relay control and input preserved through video-only recovery");
                return;
            }
            if (_ice?.DropDirectControlBinding == true)
            {
                if (!directControlUnavailable || viewer.MigratedControlStream is not null ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("A dropped direct control binding did not preserve Relay control and direct video");
                Console.WriteLine($"PASS lost direct control binding preserved the approved session; approval-to-first-frame {Stopwatch.GetElapsedTime(state.ApprovedAt, state.FirstFrameAt).TotalMilliseconds:F2} ms");
            }
            if (_ice?.ExpectLegacyControl == true)
            {
                if (viewer.SupportsControlFallback || viewer.MigratedControlStream is not null ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("Expected direct video and the original Relay control without migration");
                if (!_ice.DisableDirectControlMigration)
                    Console.WriteLine("PASS older Host ignores the direct control capability and retains authorized Relay control with direct TCP video");
            }
            if (_ice?.MeasureRelayControlBaseline == true)
            {
                if (viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay) || viewer.MigratedControlStream is not null)
                    throw new IOException("The baseline did not retain direct video and Relay control");
                Console.WriteLine("ADAPTIVE_CONTROL_SAMPLE " + JsonSerializer.Serialize(new
                {
                    Scenario = "relay-control",
                    ApprovalToFirstFrameMs = Stopwatch.GetElapsedTime(state.ApprovedAt, state.FirstFrameAt).TotalMilliseconds
                }));
            }
            if (_ice?.MoveControlToDirectTcp == true)
            {
                while (!viewer.UsesMigratedDirectControl)
                {
                    state.MigrationRead = viewer.ReadControl(_ct);
                    while (!viewer.UsesMigratedDirectControl && !state.MigrationRead.IsCompleted) await Task.Delay(10, _ct);
                    if (!state.MigrationRead.IsCompleted) break;
                    await state.MigrationRead;
                    state.MigrationRead = null;
                }
                state.FirstFrameToDirectControlMs = Stopwatch.GetElapsedTime(state.FirstFrameAt).TotalMilliseconds;
            }
            if (_ice?.MeasureControlTraffic == true)
            {
                await VerifyControlTrafficAsync(viewer, transport, frame, state, idleHost);
                return;
            }
            if (_ice?.BackgroundRecovery == true)
                await VerifyBackgroundIceRecoveryAsync(viewer, transport, frame, state, iceDiagnostics);

            var rejectedUpgrade = _ice is { BackgroundRecovery: true, ExpectUdp: false } ? state.Upgrade : null;
            await VerifyAttachmentsAndTransfersAsync(viewer, files, frame, state, expectDirectTcp, directAttachments);

            if (await VerifyControlHandoffAndFallbackAsync(viewer, files, frame, state))
                return;

            await using var resume = new TransferResumeState();
            bool sameSessionFileRecovery = _ice?.SameSessionFileRecovery == true;
            if (sameSessionFileRecovery && (!viewer.SupportsFileRecovery || !viewer.FileUsesDirectTcp))
                throw new IOException("The fixture did not negotiate direct file recovery");
            bool interruptTcpUpload = (_ice is null || sameSessionFileRecovery) && viewer.SupportsFileResume;
            byte[]? interruptedPayload = viewer.ControlUsesQuic || interruptTcpUpload
                ? RandomNumberGenerator.GetBytes(6 * 1024 * 1024) : null;
            using var interruptedUpload = interruptedPayload is null ? null : new MemoryStream(interruptedPayload);
            if (interruptedUpload is not null && !interruptTcpUpload)
            {
                if (!viewer.FileUsesQuic || !viewer.SupportsFileResume || viewer.FileScope is null)
                    throw new IOException("QUIC fixture did not negotiate a resumable file channel");
                var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var interrupted = files.Upload("resumed.bin", interruptedUpload, false, _ct,
                    progress: sample => { if (sample.Completed >= 128 * 1024) partial.TrySetResult(); }, resume: resume);
                if (await Task.WhenAny(partial.Task, interrupted).WaitAsync(_ct) == interrupted)
                {
                    await interrupted;
                    throw new IOException("QUIC upload completed before the network cut");
                }
                await CutUdpAndRecoverAsync(viewer, state);
                try
                {
                    await interrupted.WaitAsync(_ct);
                    throw new InvalidOperationException("Interrupted QUIC upload unexpectedly completed");
                }
                catch (IOException) when (resume.Available) { }
            }
            else if (_ice?.ControlIdleSoak != true) await CutUdpAndRecoverAsync(viewer, state);

            await VerifyScalingFallbackAndInterruptedTcpUploadAsync(viewer, transport, files, frame, state,
                rejectedUpgrade, sameSessionFileRecovery, interruptTcpUpload, interruptedPayload, interruptedUpload, resume);

            viewer.Dispose();
            await EventAsync("session-ended");
            if (_ice?.DisableDirectControlMigration == true)
            {
                if (!_migrationDisabledByHost) throw new IOException("Host did not confirm that the migration rollback switch was applied");
                Console.WriteLine("PASS Host rollback keeps authorized Relay control and direct TCP video");
            }
            if (!_inputReachedHost) throw new IOException("Synthetic Host did not accept the remote input through Relay");
            if (_ice is { SameSessionControlFallback: true } or { MoveControlToDirectTcp: true })
            {
                if (!_handoffReleased) throw new IOException("The Host did not release both held inputs at control handoff");
                Console.WriteLine("PASS control handoff released the held key and mouse button before accepting TCP control");
            }
            else if (_ice?.ExpectQuicControl == true)
            {
                if (!_heldInputsReleased) throw new IOException("Host did not release the held key and button before reconnecting");
                Console.WriteLine("PASS Host released held keyboard and mouse input before Relay reconnect");
            }
            await EventAsync("listening");

            await VerifyPathCacheAndReconnectAsync(viewer, state, pathCache, candidateClock, profile,
                sameSessionFileRecovery, interruptedPayload, interruptedUpload, resume, tcpReconnect);
        }

        private async Task VerifyRelayVideo(SessionClient viewer, FileTransferClient files, MediaFrame first, Packet? offer, Action verifyProbe)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            var nat = Nat;
            bool blocked = nat?.Mode == "blocked" || AttachmentLoss?[0].Confirmations == 3;
            bool idle = nat?.Mode == "idle";
            deadline.CancelAfter(TimeSpan.FromSeconds(idle ? 65 : nat is null && !EmptyIceBeforeRelay ? 28 : 48));
            var ct = deadline.Token;
            if (!viewer.SupportsQuicRecovery) throw new IOException("Relay recovery not negotiated");
            string? confirmedPath = null;
            viewer.IceRecoveryDiagnostic += message =>
            {
                if (message.StartsWith("video_path state=confirmed ", StringComparison.Ordinal)) confirmedPath = message;
            };
            var control = viewer.Control;
            var media = viewer.Media;
            long previous = 0;
            long last = first.Sequence;
            for (int round = blocked ? -1 : 0; round < (blocked ? 1 : 2); round++)
            {
                while (offer is null || offer.Kind != QuicRecoveryProtocol.RelayOfferKind)
                {
                    if (offer?.Kind == QuicRecoveryProtocol.IceOfferKind)
                    {
                        if (!EmptyIceBeforeRelay) throw new IOException("RelayOnly attempted ICE");
                        Packet? description = null;
                        var failed = await viewer.ProbeQuicRecovery(offer, ct, packet => description = packet);
                        if (description != QuicRecoveryProtocol.IceDescription(offer.Sequence, null) ||
                            failed != QuicRecoveryProtocol.Result(offer.Sequence, 0)) throw new IOException("Empty ICE reply");
                        await viewer.WriteControl(description, ct);
                        await viewer.WriteControl(failed, ct);
                        previous = offer.Sequence;
                        Console.WriteLine("PASS empty ICE answered before Relay registration");
                    }
                    var read = viewer.ReadControl(ct);
                    while (!idle && !read.IsCompleted)
                    {
                        var wss = await viewer.Video.Read(ct);
                        last = wss.Sequence;
                    }
                    offer = await read;
                }
                if (EmptyIceBeforeRelay && previous == 0 || !QuicRecoveryProtocol.IsRelayOffer(offer, previous)) throw new IOException("Bad relay offer");
                if (round < 0)
                {
                    long began = Stopwatch.GetTimestamp();
                    var probe = viewer.ProbeQuicRecovery(offer, ct);
                    int frames = 0;
                    do
                    {
                        var current = await viewer.Video.Read(ct);
                        if (current.Sequence <= last || viewer.Video.TransportName != "TCP/TLS")
                            throw new IOException("Standby video regressed during blocked registration");
                        last = current.Sequence;
                        frames++;
                    } while (!probe.IsCompleted);
                    var failure = await probe;
                    verifyProbe();
                    if (failure != QuicRecoveryProtocol.Result(offer.Sequence, 0) || frames < 2)
                        throw new IOException("Expected bounded registration failure with continuous WSS video");
                    await viewer.WriteControl(failure, ct);
                    Console.WriteLine($"PASS blocked {(nat is null ? "attachment" : "registration")} WSS_frames={frames} elapsed_ms={Stopwatch.GetElapsedTime(began).TotalMilliseconds:F1}");
                    previous = offer.Sequence;
                    offer = null;
                    continue;
                }
                if (blocked) nat?.Unblock();
                var registering = viewer.ProbeQuicRecovery(offer, ct);
                bool hints = nat?.Mode == "both" && round == 0;
                if (hints) await nat!.WhileRegistering(viewer.NetworkChanged, ct);
                var result = await registering;
                verifyProbe();
                if (hints) viewer.NetworkChanged();
                await viewer.WriteControl(result, ct);
                if (result.Width == 0) throw new IOException("QUIC Relay did not attach");
                MediaFrame frame;
                do { frame = await viewer.Video.Read(ct); }
                while (viewer.Video.TransportName != "UDP");
                viewer.ConfirmVideoPath(frame);
                if (!MediaProtocol.CanStartPath(frame) || frame.Sequence <= last || viewer.UsesIceVideo ||
                    viewer.ReadConfirmedPaths() is not { Video: SessionPath.RelayQuic, VideoFamily: System.Net.Sockets.AddressFamily.InterNetwork } ||
                    viewer.ControlUsesQuic ||
                    viewer.FileUsesQuic || viewer.ClipboardUsesQuic || viewer.AudioUsesQuic || viewer.AudioUsesDatagrams)
                    throw new IOException("Wrong relay path");
                if (confirmedPath?.Contains($" attempt={offer.Sequence} ", StringComparison.Ordinal) != true)
                    throw new IOException("Relay upgrade diagnostic lost its attempt");
                confirmedPath = null;
                if (EmptyIceBeforeRelay && viewer.ReadConfirmedPaths()?.Preference != AddressFamilyPreference.IPv6Only)
                    throw new IOException("Relay upgrade changed the configured IPv6-only policy");
                await Wire.Write(media!, QuicRecoveryProtocol.Fallback(previous), ct);
                await Wire.Write(media!, QuicRecoveryProtocol.Fallback(offer.Sequence + 1), ct);
                if (hints) viewer.NetworkChanged();
                if (EmptyIceBeforeRelay && round == 0)
                {
                    var hold = Stopwatch.StartNew();
                    long ping = 10;
                    do
                    {
                        var until = hold.Elapsed + TimeSpan.FromSeconds(2);
                        do { frame = await viewer.Video.Read(ct); } while (hold.Elapsed < until);
                        viewer.ConfirmVideoPath(frame);
                        if (viewer.ReadConfirmedPaths()?.Video != SessionPath.RelayQuic || viewer.UsesIceVideo)
                            throw new IOException("Healthy Relay QUIC was interrupted or reported as P2P");
                        await viewer.WriteControl(new("ping-v2", ++ping), ct);
                        while (true)
                        {
                            var next = await viewer.ReadControl(ct);
                            if (next.Kind == "pong-v2" && next.Sequence == ping) break;
                            if (next.Kind is QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.RelayOfferKind or QuicRecoveryProtocol.OfferKind)
                                throw new IOException("Overlapping recovery during healthy Relay QUIC");
                        }
                    } while (hold.Elapsed <= QuicRecoveryProtocol.MinimumRetryInterval);
                    Console.WriteLine($"PASS healthy Relay QUIC with ICE enabled hold_ms={hold.ElapsedMilliseconds}");
                }
                if (idle && round == 0)
                    frame = await VerifyQuietRelay(viewer, frame, ct);
                for (int i = 0; !idle && i < 5; i++)
                {
                    frame = await viewer.Video.Read(ct);
                    if (viewer.Video.TransportName != "UDP") throw new IOException("Stale fallback changed the current route");
                }
                Task<MediaFrame>? quietRead = null;
                if (hints) Console.WriteLine("PASS unchanged route survives duplicate registration, staged and active network hints");
                if (idle && round == 0)
                {
                    quietRead = viewer.Video.Read(ct);
                    await Task.Delay(2500, ct);
                    if (quietRead.IsCompleted) throw new IOException("Desktop still updating before idle remap");
                    await viewer.WriteControl(new Packet("ping-v2", 9), ct);
                }
                var payload = RandomNumberGenerator.GetBytes(256 * 1024);
                using var source = new MemoryStream(payload);
                string file = $"switch-{round}.bin";
                var upload = files.Upload(file, source, false, ct);
                var start = Stopwatch.GetTimestamp();
                last = frame.Sequence;
                bool remap = nat is not null && round == 0 && !blocked;
                if (remap) nat!.Remap();
                else if (round == 1 && nat is not null)
                {
                    nat.VerifyNewPair();
                    await Wire.Write(media!, QuicRecoveryProtocol.Fallback(offer.Sequence), ct);
                }
                else if (round == 1) (CutRelayMapping ?? throw new IOException("Missing UDP fault fixture"))(offer.Sequence);
                else await Wire.Write(media!, QuicRecoveryProtocol.Fallback(offer.Sequence), ct);
                if (quietRead is not null)
                {
                    frame = await quietRead.WaitAsync(TimeSpan.FromSeconds(16), ct);
                    if (viewer.Video.TransportName == "UDP") throw new IOException("Expected fresh standby frame after idle remap");
                }
                else
                {
                    do { frame = await viewer.Video.Read(ct); }
                    while (viewer.Video.TransportName == "UDP");
                }
                viewer.ConfirmVideoPath(frame);
                if (!MediaProtocol.CanStartPath(frame) || frame.Sequence <= last ||
                    viewer.ReadConfirmedPaths() is not { Video: SessionPath.Relay, VideoFamily: null } ||
                    viewer.Control != control || viewer.Media != media) throw new IOException("Invalid WSS fallback");
                if (EmptyIceBeforeRelay)
                {
                    if (viewer.ReadConfirmedPaths()?.Preference != AddressFamilyPreference.IPv6Only)
                        throw new IOException("WSS fallback changed the configured IPv6-only policy");
                    Console.WriteLine("PASS IPv6-only empty ICE permits IPv4 QUIC Relay and preserves policy on WSS fallback");
                }
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (confirmedPath?.Contains($" attempt={offer.Sequence} ", StringComparison.Ordinal) != true ||
                    !confirmedPath.Contains(" transport=relay_wss ", StringComparison.Ordinal) ||
                    !long.TryParse(confirmedPath.Split("first_frame_ms=").Last().Split(' ')[0], out var wait) ||
                    wait < 0 || wait > elapsed + 1)
                    throw new IOException("WSS first-frame diagnostic used another attempt or the session start");
                if (remap) nat!.VerifyCut();
                if (idle && remap) await viewer.WriteControl(new Packet("ping-v2", 10), ct);
                await upload;
                if (!(await File.ReadAllBytesAsync(Path.Combine(_root, file), ct)).SequenceEqual(payload))
                    throw new IOException("File changed during relay fallback");
                string fault = remap ? $"nat={nat!.Mode}" : $"mapping_cut={round == 1 && nat is null}";
                Console.WriteLine($"PASS WSS -> Relay QUIC -> WSS sequence={offer.Sequence} budget={result.Width} {fault} fallback_ms={elapsed:F1} upload={payload.Length}");
                previous = offer.Sequence;
                offer = null;
                last = frame.Sequence;
            }
        }

        private static async Task<MediaFrame> VerifyQuietRelay(SessionClient viewer, MediaFrame first, CancellationToken ct)
        {
            // Exceed both the native idle timeout and the complete Relay attempt budget.
            var timer = Stopwatch.StartNew();
            var read = viewer.Video.Read(ct);
            for (int ping = 4; ping <= 7; ping++)
            {
                await Task.Delay(4250, ct);
                await viewer.WriteControl(new Packet("ping-v2", ping), ct);
                while (true)
                {
                    var packet = await viewer.ReadControl(ct);
                    if (packet.Kind == "pong-v2" && packet.Sequence == ping) break;
                    if (packet.Kind is QuicRecoveryProtocol.RelayOfferKind or QuicRecoveryProtocol.IceOfferKind or QuicRecoveryProtocol.OfferKind)
                        throw new IOException("Overlapping probe on healthy Relay QUIC");
                }
                if (read.IsCompleted)
                    throw new IOException($"Unexpected frame while quiet: {(await read).Sequence}, {viewer.Video.TransportName}");
            }
            long quiet = timer.ElapsedMilliseconds;
            await viewer.WriteControl(new Packet("keyframe-v2", 8), ct);
            var refreshed = await read.WaitAsync(TimeSpan.FromSeconds(4), ct);
            viewer.ConfirmVideoPath(refreshed);
            if (viewer.Video.TransportName != "UDP" || viewer.ReadConfirmedPaths()?.Video != SessionPath.RelayQuic ||
                !MediaProtocol.CanStartPath(refreshed) || refreshed.Sequence <= first.Sequence)
                throw new IOException("Healthy idle Relay did not resume on the original QUIC connection");
            Console.WriteLine($"PASS quiet Relay idle_ms={quiet} refresh_ms={timer.ElapsedMilliseconds - quiet} path=RelayQuic");
            return refreshed;
        }

        private async Task VerifyControlTrafficAsync(SessionClient viewer, DeviceRelayTransport transport,
            MediaFrame frame, PrimarySessionState state, HostResourceSample? idleHost)
        {
            var ice = _ice!;
            var expectedControl = ice.MoveControlToDirectTcp ? SessionPath.PeerTcp : SessionPath.Relay;
            var expectedPaths = new SessionPaths(SessionPath.PeerTcp, expectedControl);
            const int requests = 12;
            var hostSamples = new List<HostResourceSample>(requests);
            long trafficStarted = Stopwatch.GetTimestamp();
            var initial = transport.ControlRelayTraffic;
            var activeHost = ReadHostResources();
            long lastFrame = frame.Sequence;
            for (int ping = 0; ping < requests; ping++)
            {
                long sequence = state.FirstPing + ping + 1;
                await viewer.WriteControl(new("ping-v2", Sequence: sequence), _ct);
                var reply = await (state.MigrationRead ?? viewer.ReadControl(_ct));
                state.MigrationRead = null;
                while (reply.Kind != "pong-v2" || reply.Sequence != sequence)
                    reply = await viewer.ReadControl(_ct);
                do { lastFrame = (await viewer.Video.Read(_ct)).Sequence; }
                while (Stopwatch.GetElapsedTime(trafficStarted) < TimeSpan.FromSeconds(ping + 1));
                if (viewer.ReadSessionPaths() != expectedPaths)
                    throw new IOException("Control traffic measurement changed paths");
                hostSamples.Add(ReadHostResources());
            }
            var final = transport.ControlRelayTraffic;
            long relayRx = final.ReadBytes - initial.ReadBytes;
            long relayTx = final.WrittenBytes - initial.WrittenBytes;
            if (lastFrame <= frame.Sequence || relayTx <= 0 || (ice.MoveControlToDirectTcp ? relayRx != 0 : relayRx <= 0))
                throw new IOException("Unexpected steady-state Relay traffic or no advancing video");
            double durationMs = Stopwatch.GetElapsedTime(trafficStarted).TotalMilliseconds;
            viewer.Dispose();
            await EventAsync("session-ended", rejectApproval: true);
            await EventAsync("listening", rejectApproval: true);
            var releasedHost = ReadHostResources();
            if (_nativeResourcesReleased != true)
                throw new IOException("Host did not confirm release of native session resources");
            Console.WriteLine("ADAPTIVE_CONTROL_TRAFFIC " + JsonSerializer.Serialize(new
            {
                Scenario = ice.MoveControlToDirectTcp ? "direct-control-migration" : "relay-control",
                DurationMs = durationMs,
                Requests = requests,
                RelayReadBytes = relayRx,
                RelayWrittenBytes = relayTx,
                HostCpuMs = hostSamples[^1].CpuMs - activeHost.CpuMs,
                HostPeakWorkingSetBytes = hostSamples.Max(static sample => sample.WorkingSetBytes),
                HostPeakPrivateBytes = hostSamples.Max(static sample => sample.PrivateBytes),
                HostPeakHandles = hostSamples.Max(static sample => sample.Handles),
                HostIdle = idleHost,
                HostAfterDisconnect = releasedHost,
                HostNativeResourcesReleased = _nativeResourcesReleased
            }));
            await StopAndVerifyProcessAsync();
        }

        private static bool NominationRecorded(string line, string result, long attempt) =>
            line.StartsWith($"ice_nomination result={result} elapsed_ms=", StringComparison.Ordinal) &&
            line.Contains($" attempt={attempt} ", StringComparison.Ordinal);

        private async Task VerifyBackgroundIceRecoveryAsync(SessionClient viewer, DeviceRelayTransport transport,
            MediaFrame frame, PrimarySessionState state, List<string> iceDiagnostics)
        {
            var ice = _ice!;
            var controlBefore = viewer.Control;
            var dataBefore = viewer.Data;
            var clipboardBefore = viewer.ClipboardData;
            var audioBefore = viewer.AudioData;

            async Task<Packet> ReadIceOffer()
            {
                while (true)
                {
                    var packet = await Wire.Read(viewer.Control, _ct);
                    if (packet.Kind == QuicRecoveryProtocol.IceOfferKind) return packet;
                }
            }

            Task<Packet>? pendingOffer = null;
            long? firstRelayFrameAt = null;
            if (ice.StartWithDirectTcp)
            {
                if (state.Upgrade is not null || viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerTcp, SessionPath.Relay))
                    throw new IOException("ICE offered before direct TCP video needed recovery");
                pendingOffer = ReadIceOffer();
                long healthyAt = Stopwatch.GetTimestamp();
                long idleRelayBytes = transport.VideoRelayReceivedBytes;
                long lastControlPingAt = healthyAt;
                var directHold = TimeSpan.FromSeconds(ice.DirectTcpSoak ? 35 : 2);
                do
                {
                    await viewer.Video.Read(_ct);
                    long now = Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(lastControlPingAt, now) >= TimeSpan.FromSeconds(5))
                    {
                        await Wire.Write(viewer.Control, new("ping-v2", Sequence: state.IceProbePing++), _ct);
                        lastControlPingAt = now;
                    }
                } while (Stopwatch.GetElapsedTime(healthyAt) < directHold);
                if (pendingOffer.IsCompleted || !viewer.UsesDirectTcpVideo)
                    throw new IOException("An ICE probe displaced healthy direct TCP video");
                if (ice.DirectTcpSoak && transport.VideoRelayReceivedBytes != idleRelayBytes)
                    throw new IOException("The idle standby received downstream data while direct video was healthy");
                long directCutAt = Stopwatch.GetTimestamp();
                long relayBytes = transport.VideoRelayReceivedBytes;
                (viewer.DirectVideoStream ?? throw new IOException("Direct video did not negotiate standby with ICE enabled")).Dispose();
                MediaFrame fallback;
                do { fallback = await viewer.Video.Read(_ct); } while (viewer.UsesDirectTcpVideo);
                if (!fallback.KeyFrame || fallback.Sequence <= frame.Sequence || viewer.VideoFallback != TcpVideoFallbackProtocol.Reason ||
                    transport.VideoRelayReceivedBytes <= relayBytes)
                    throw new IOException("Direct TCP did not restore video over Relay before ICE nomination");
                firstRelayFrameAt = Stopwatch.GetTimestamp();
                state.DirectToRelayMs = Stopwatch.GetElapsedTime(directCutAt, firstRelayFrameAt.Value).TotalMilliseconds;
                Console.WriteLine($"PASS direct TCP interruption restores Relay video in {state.DirectToRelayMs:F1} ms before ICE recovery");
                if (ice.DirectTcpSoak) Console.WriteLine("PASS standby Relay survives 35 seconds without video under a 30-second Relay idle timeout");
            }

            if (viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
                throw new IOException("The initial session path must report Relay for both video and control");
            state.Upgrade ??= await (pendingOffer ?? ReadIceOffer());

            async Task<Task<Packet>> StartProbe(Packet offer)
            {
                var localDescription = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
                var probe = viewer.ProbeQuicRecovery(offer, _ct, description => localDescription.SetResult(description));
                await Wire.Write(viewer.Control, await localDescription.Task.WaitAsync(_ct), _ct);
                return probe;
            }

            var probe = await StartProbe(state.Upgrade);
            await Wire.Write(viewer.Control, new("ping-v2", Sequence: state.IceProbePing), _ct);
            while (await Wire.Read(viewer.Control, _ct) is not { Kind: "pong-v2" } pong || pong.Sequence != state.IceProbePing) { }
            var result = await probe;
            await Wire.Write(viewer.Control, result, _ct);

            if (ice.InterruptHostProbe)
            {
                var nextOffer = ReadIceOffer();
                int tcpFrames = 0;
                while (!nextOffer.IsCompleted)
                {
                    var interim = await viewer.Video.Read(_ct);
                    if (viewer.Video.TransportName != "TCP/TLS" || interim.Sequence <= frame.Sequence || interim.Data.Length == 0)
                        throw new IOException("The cancelled ICE attempt interrupted TCP video during the retry cooldown");
                    tcpFrames++;
                }
                var retry = await nextOffer;
                if (tcpFrames == 0) throw new IOException("No TCP video observed during ICE retry cooldown");
                if (result.Width != 0 || retry.Sequence != state.Upgrade.Sequence + 1 || retry.QuicTicket == state.Upgrade.QuicTicket)
                    throw new IOException("ICE network change did not create a fresh attempt and ticket");
                var retryProbe = await StartProbe(retry);
                result = await retryProbe;
                await Wire.Write(viewer.Control, result, _ct);
                foreach (string message in iceDiagnostics) Console.WriteLine(message);
                if (!iceDiagnostics.Any(line => NominationRecorded(line, "failed", state.Upgrade.Sequence)) ||
                    !iceDiagnostics.Any(line => NominationRecorded(line, "nominated", retry.Sequence)))
                    throw new IOException("Viewer ICE diagnostics did not distinguish the cancelled attempt from the staged retry");
                Console.WriteLine($"PASS TCP video continued during the ICE retry cooldown: frames={tcpFrames}");
                Console.WriteLine("PASS interrupted background ICE releases the old attempt and offers a fresh ticket without reconnecting");
            }

            if (ice.ExpectUdp)
            {
                if (result.Width == 0) throw new IOException("Background ICE did not attach a QUIC transport");
                MediaFrame firstUdp;
                do { firstUdp = await viewer.Video.Read(_ct); }
                while (viewer.Video.TransportName != "UDP");
                viewer.ConfirmVideoPath(firstUdp);
                if (viewer.ReadConfirmedPaths() is not { Video: SessionPath.PeerQuic, Control: SessionPath.Relay } ||
                    !firstUdp.KeyFrame || !viewer.UsesIceVideo ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerQuic, SessionPath.Relay))
                    throw new IOException("Background ICE video did not begin with a keyframe");
                if (!iceDiagnostics.Any(line => line.StartsWith($"quic_video_complete frame={firstUdp.Sequence} key=True ", StringComparison.Ordinal)) ||
                    !iceDiagnostics.Any(static line => line.StartsWith("quic_video_receive result=selected ", StringComparison.Ordinal)))
                    throw new IOException("Viewer did not diagnose the reassembled QUIC keyframe and its path selection");
                Console.WriteLine("PASS Viewer diagnoses the completed QUIC keyframe and its path selection");
                state.UpgradeMs = Stopwatch.GetElapsedTime(state.FirstFrameAt).TotalMilliseconds;
                if (firstRelayFrameAt is { } relayAt) state.RelayToUpgradeMs = Stopwatch.GetElapsedTime(relayAt).TotalMilliseconds;
                state.RelayVideoBytesAtUpgrade = transport.VideoRelayReceivedBytes;
                long observationAt = Stopwatch.GetTimestamp();
                do { await viewer.Video.Read(_ct); }
                while (Stopwatch.GetElapsedTime(observationAt) < TimeSpan.FromMilliseconds(250));
                if (viewer.Video.TransportName != "UDP") throw new IOException("Background ICE did not remain active during the measurement window");
                state.RelayVideoBytesDuringUpgrade = transport.VideoRelayReceivedBytes - state.RelayVideoBytesAtUpgrade.Value;
                if (ice.BackgroundIdleSoak)
                {
                    state.ClipboardOfferBeforeSoak = (await ClipboardContentWire.Read(viewer.ClipboardData!, _ct)).Update.Content.Files;
                    if (state.ClipboardOfferBeforeSoak is null) throw new IOException("Initial clipboard offer was missing");
                    var endAudioDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    async Task DrainAudioWhileSoaking()
                    {
                        var stream = viewer.AudioData ?? throw new IOException("Audio stream is missing");
                        while (!endAudioDrain.Task.IsCompleted) await AudioProtocol.Read(stream, _ct);
                    }
                    var audioDrain = DrainAudioWhileSoaking();
                    try
                    {
                        long healthyAt = Stopwatch.GetTimestamp();
                        long lastPingAt = healthyAt;
                        do
                        {
                            await viewer.Video.Read(_ct);
                            if (viewer.Video.TransportName != "UDP") throw new IOException("Recovered ICE video switched before UDP was cut");
                            long now = Stopwatch.GetTimestamp();
                            if (Stopwatch.GetElapsedTime(lastPingAt, now) < TimeSpan.FromSeconds(5)) continue;
                            long heartbeatSequence = ++state.IceProbePing;
                            await Wire.Write(viewer.Control, new("ping-v2", Sequence: heartbeatSequence), _ct);
                            while (await Wire.Read(viewer.Control, _ct) is not { Kind: "pong-v2" } pong || pong.Sequence != heartbeatSequence) { }
                            lastPingAt = now;
                        } while (Stopwatch.GetElapsedTime(healthyAt) < TimeSpan.FromSeconds(35));
                    }
                    finally
                    {
                        endAudioDrain.TrySetResult();
                        await audioDrain.WaitAsync(_ct);
                    }
                    if (transport.VideoRelayReceivedBytes != state.RelayVideoBytesAtUpgrade + state.RelayVideoBytesDuringUpgrade)
                        throw new IOException("Relay forwarded video while the recovered UDP path was healthy");
                }
                if (ice.ValidateRecovered is { } validate) await validate(viewer, _ct);
            }
            else if (result.Width != 0 || (await viewer.Video.Read(_ct)).Data.Length == 0 || viewer.Video.TransportName != "TCP/TLS")
                throw new IOException("A rejected ICE upgrade interrupted the TCP video path");

            if (ice.FailQuicAfterNomination)
            {
                foreach (string message in iceDiagnostics) Console.WriteLine(message);
                if (!iceDiagnostics.Any(line => NominationRecorded(line, "nominated", state.Upgrade.Sequence)) ||
                    !iceDiagnostics.Any(line => line.StartsWith($"ice_fallback reason=quic_failed attempt={state.Upgrade.Sequence} ", StringComparison.Ordinal)))
                    throw new IOException("Viewer ICE diagnostics did not identify the failed QUIC attachment");
            }
            if (viewer.ControlUsesQuic ||
                !ReferenceEquals(viewer.Control, controlBefore) || !ReferenceEquals(viewer.Data, dataBefore) ||
                !ReferenceEquals(viewer.AudioData, audioBefore) || !ReferenceEquals(viewer.ClipboardData, clipboardBefore))
                throw new IOException("Background ICE changed an established business channel");
            Console.WriteLine(ice.ExpectUdp
                ? "PASS background ICE upgrades TCP video after first frame with unchanged control, file, audio and clipboard"
                : "PASS an unsuccessful background ICE attempt leaves TCP video and business channels active");
        }

        private async Task CutUdpAndRecoverAsync(SessionClient viewer, PrimarySessionState state)
        {
            if (_ice?.CutUdp is not { } cutUdp) return;
            long cutAt = Stopwatch.GetTimestamp();
            cutUdp();
            if (viewer.ControlUsesQuic)
            {
                using var loss = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                loss.CancelAfter(TimeSpan.FromSeconds(25));
                async Task ReadUntilFallback()
                {
                    do { await viewer.Video.Read(loss.Token); }
                    while (viewer.Video.TransportName == "UDP");
                }
                var fallbackVideo = ReadUntilFallback();
                try
                {
                    while (true) await Wire.Read(viewer.Control, loss.Token);
                }
                catch (IOException error) when (!loss.IsCancellationRequested)
                {
                    var recovery = ConnectionRecovery.EvaluateTransportFailure(error, viewer.VerifiedFingerprint == _fingerprint,
                        viewer.ControlUsesQuic, recoveringNetwork: false, usesRelay: true);
                    if (!recovery.Retry || !recovery.ForceTcp || !recovery.RecoveringNetwork)
                        throw new IOException("Client recovery did not select TCP after losing QUIC control", error);
                    state.ReplacementNetwork = recovery.ForceTcp ? NetworkMode.Tcp : NetworkMode.Auto;
                }
                try { await fallbackVideo; }
                catch (IOException) when (!loss.IsCancellationRequested) { }
                Console.WriteLine("PASS loss of the nominated path closes the QUIC control stream");
                return;
            }
            using var fallback = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            fallback.CancelAfter(TimeSpan.FromSeconds(25));
            MediaFrame recovered;
            do { recovered = await viewer.Video.Read(fallback.Token); }
            while (viewer.Video.TransportName == "UDP");
            if (viewer.UsesIceVideo || viewer.Video.TransportName != "TCP/TLS" ||
                _ice.BackgroundRecovery && viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay) ||
                recovered.Codec == MediaCodec.H264 && !recovered.KeyFrame)
                throw new IOException("Established P2P video did not recover on Relay");
            state.FallbackMs = Stopwatch.GetElapsedTime(cutAt).TotalMilliseconds;
            if (_ice.BackgroundRecovery)
            {
                state.ViewerFallbackReason = viewer.VideoFallback;
                if (_ice.StartWithDirectTcp && state.ViewerFallbackReason is not ("udp-host-fallback" or "udp-datagrams-silent" or "udp-interrupted"))
                    throw new IOException("The second fallback reported the earlier direct TCP failure");
                await Wire.Write(viewer.Control, new("ping-v2", Sequence: 17, QueryVideoQueue: true), fallback.Token);
                Packet response;
                do { response = await Wire.Read(viewer.Control, fallback.Token); }
                while (response is not { Kind: "pong-v2", Sequence: 17 });
                state.HostFallbackReason = response.VideoFallbackReason;
            }
            Console.WriteLine("PASS loss of the nominated UDP path switches to Relay in the same approved session");
            if (_ice.BackgroundIdleSoak)
                Console.WriteLine("PASS Relay video standby survives 35 seconds after background ICE upgrade with a 30-second Relay idle limit");
        }

        private async Task VerifyAttachmentsAndTransfersAsync(SessionClient viewer, FileTransferClient files,
            MediaFrame frame, PrimarySessionState state, bool expectDirectTcp, HashSet<string> directAttachments)
        {
            var audio = await AudioProtocol.Read(viewer.AudioData ?? throw new IOException("Audio stream is missing"), _ct);
            if (audio.Data.Length == 0) throw new IOException("Audio is empty");
            if (state.ClipboardOfferBeforeSoak is null && (await ClipboardContentWire.Read(viewer.ClipboardData!, _ct)).Update.Content.Files is null)
                throw new IOException("Host clipboard offer was missing");
            if (expectDirectTcp)
            {
                if (!directAttachments.SetEquals(["file-direct-selected", "clipboard-direct-selected", "audio-direct-selected"]))
                    throw new IOException("Business attachments did not use the approved direct TCP path");
                if (viewer.FilePath != SessionPath.PeerTcp || viewer.ClipboardPath != SessionPath.PeerTcp ||
                    viewer.AudioPath != SessionPath.PeerTcp || _ice?.MoveControlToDirectTcp != true && viewer.ReadSessionPaths().Control != SessionPath.Relay)
                    throw new IOException("Mixed session statistics mislabeled the active business channels");
                Console.WriteLine($"PASS file, clipboard and audio use pinned direct TCP with {viewer.ReadSessionPaths().Control} control");
            }
            else if (directAttachments.Count != 0) throw new IOException("A direct attachment used an unverified route");
            if (_ice?.RequestFile == true)
                Console.WriteLine(viewer.ClipboardUsesQuic
                    ? "PASS TLS audio and QUIC clipboard alongside video"
                    : "PASS TLS audio and clipboard attachments through Relay");

            byte[] payload = RandomNumberGenerator.GetBytes(1024 * 1024);
            using var upload = new MemoryStream(payload);
            var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transferring = files.Upload("uploaded.bin", upload, false, _ct, progress: sample => { if (sample.Completed > 0) inFlight.TrySetResult(); });
            await inFlight.Task.WaitAsync(_ct);
            using var controlDeadline = CancellationTokenSource.CreateLinkedTokenSource(_ct);
            controlDeadline.CancelAfter(TimeSpan.FromSeconds(1));
            long pingSequence = _ice?.BackgroundRecovery == true ? state.IceProbePing + 1 : state.FirstPing + 1;
            await viewer.WriteControl(new Packet("ping-v2", pingSequence), controlDeadline.Token);
            var response = await (state.MigrationRead?.WaitAsync(controlDeadline.Token) ?? viewer.ReadControl(controlDeadline.Token));
            while (response.Kind != "pong-v2" || response.Sequence != pingSequence)
                response = await viewer.ReadControl(controlDeadline.Token);
            if (viewer.FileUsesQuic && (await viewer.Video.Read(controlDeadline.Token)).Data.Length == 0)
                throw new IOException("Video did not deliver a frame during the QUIC upload");
            if (transferring.IsCompleted) throw new IOException("Control was checked only after the file completed");
            await transferring;
            if (!(await File.ReadAllBytesAsync(Path.Combine(_root, "uploaded.bin"), _ct)).SequenceEqual(payload))
                throw new IOException("Relay file payload changed");
            if (_ice?.DirectTcpSoak == true)
                Console.WriteLine("PASS first file operation after 35 seconds without a file request verifies the original channel and upload bytes");
            Console.WriteLine(viewer.FileUsesQuic
                ? "PASS production QUIC file upload with concurrent " + (viewer.ControlUsesQuic ? "QUIC" : "Relay") + " control pong and video"
                : $"PASS {viewer.ReadSessionPaths().Control} control pong within one second during a paced file upload");

            if (viewer.ControlUsesQuic)
            {
                var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var download = files.Download("uploaded.bin",
                    length => length == payload.Length ? new DownloadSink(payload) : throw new IOException("Unexpected download size"),
                    _ct, progress: sample => { if (sample.Completed > 0) downloading.TrySetResult(); });
                if (await Task.WhenAny(downloading.Task, download).WaitAsync(_ct) == download)
                {
                    await download;
                    throw new IOException("Download completed before the concurrent control check");
                }
                using var downloadDeadline = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                downloadDeadline.CancelAfter(TimeSpan.FromSeconds(1));
                await Wire.Write(viewer.Control, new Packet("ping-v2", 5), downloadDeadline.Token);
                while (await Wire.Read(viewer.Control, downloadDeadline.Token) is not { Kind: "pong-v2", Sequence: 5 }) { }
                if ((await viewer.Video.Read(downloadDeadline.Token)).Data.Length == 0 || download.IsCompleted)
                    throw new IOException("QUIC control and video were not checked during the download");
                await download;
                Console.WriteLine("PASS production QUIC download with concurrent QUIC control pong and video");
            }
        }

        private async Task<bool> VerifyControlHandoffAndFallbackAsync(SessionClient viewer, FileTransferClient files,
            MediaFrame frame, PrimarySessionState state)
        {
            if (_ice?.MoveControlToDirectTcp == true)
            {
                var videoBefore = viewer.Video;
                var fileBefore = viewer.Data;
                if (!viewer.UsesMigratedDirectControl || viewer.ReadSessionPaths().Control != SessionPath.PeerTcp)
                    throw new IOException("The staged connection never became the active direct control path");
                long sequence = 5;
                async Task PingDirect(CancellationToken token)
                {
                    long next = ++sequence;
                    await viewer.WriteControl(new("ping-v2", Sequence: next), token);
                    while (await viewer.ReadControl(token) is not { Kind: "pong-v2" } pong || pong.Sequence != next) { }
                    if (!viewer.UsesMigratedDirectControl)
                        throw new IOException("Control switched away from direct TCP before the injected cut");
                }
                if (_ice.ControlIdleSoak)
                {
                    await PingDirect(_ct);
                    long started = Stopwatch.GetTimestamp();
                    long lastPing = started;
                    while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(35))
                    {
                        await viewer.Video.Read(_ct);
                        if (Stopwatch.GetElapsedTime(lastPing) < TimeSpan.FromSeconds(5)) continue;
                        await PingDirect(_ct);
                        lastPing = Stopwatch.GetTimestamp();
                    }
                }
                using var handoff = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                handoff.CancelAfter(TimeSpan.FromSeconds(8));
                var handoffToken = handoff.Token;
                await PingDirect(handoffToken);
                if (_ice.CutControlStandbyFirst)
                {
                    await StopBridgeAsync();
                    await PingDirect(handoffToken);
                    if (!ReferenceEquals(videoBefore, viewer.Video) || !ReferenceEquals(fileBefore, viewer.Data) ||
                        (await viewer.Video.Read(handoffToken)).Sequence <= frame.Sequence ||
                        !(await files.List("", 0, handoffToken)).Any(static entry => entry is { Path: "uploaded.bin", Directory: false, Length: 1048576 }))
                        throw new IOException("The standby Relay disconnect interrupted the direct session");
                    Console.WriteLine("PASS loss of standby Relay preserves active direct control, video and files");

                    var direct = viewer.MigratedControlStream ?? throw new IOException("Direct control stream missing");
                    await direct.ShutdownAsync().WaitAsync(handoffToken);
                    TransportRecovery recovery;
                    try { while (true) await viewer.ReadControl(handoffToken); }
                    catch (IOException error) when (ConnectionRecovery.IsTransient(error) && !handoffToken.IsCancellationRequested)
                    {
                        recovery = ConnectionRecovery.EvaluateTransportFailure(error, viewer.VerifiedFingerprint == _fingerprint,
                            viewer.RequiresTcpRecovery, recoveringNetwork: false, usesRelay: true);
                    }
                    if (recovery is not { Retry: true, ForceTcp: true, RecoveringNetwork: true })
                        throw new IOException("Losing both control paths did not select bounded TCP recovery");
                    viewer.Dispose();
                    await EventAsync("session-ended", rejectApproval: true);
                    await EventAsync("listening", rejectApproval: true);

                    await StartBridgeAsync();
                    using var recoveredTransport = new DeviceRelayTransport(_route, _handler(), _sockets);
                    using (var recovered = new SessionClient
                    {
                        Transport = recoveredTransport,
                        Network = NetworkMode.Tcp,
                        OpenDeviceKey = () => ECDsa.Create(_viewerKey.ExportParameters(true))
                    })
                    {
                        var reconnect = recovered.ConnectWithPassword(_route.DeviceId, 48200, _fingerprint, _user, _password,
                            (_, _) => throw new IOException("Recovery requested fresh trust"), _ct, reconnectOnly: true);
                        var request = await EventAsync("approval-request");
                        if (!request.GetProperty("reconnectOnly").GetBoolean() ||
                            request.GetProperty("deviceFingerprint").GetString() != DeviceIdentity.Fingerprint(_viewerKey))
                            throw new IOException("Recovery failed to retain reconnect-only admission for the original device");
                        await SendAsync("APPROVE " + request.GetProperty("sessionId").GetString());
                        await reconnect;
                        if (recovered.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay) ||
                            (await recovered.Video.Read(_ct)).Data.Length == 0)
                            throw new IOException("The recovered session did not receive video over Relay");
                        await recovered.WriteControl(new("ping-v2", Sequence: 1), _ct);
                        while (await recovered.ReadControl(_ct) is not { Kind: "pong-v2", Sequence: 1 }) { }
                    }
                    await EventAsync("session-ended", rejectApproval: true);
                    await StopAndVerifyProcessAsync();
                    Console.WriteLine("PASS losing both paths selects reconnect-only TCP and restores Relay video and control with the same pinned identity");
                    return true;
                }

                long relayPing = ++sequence;
                long cutAt = Stopwatch.GetTimestamp();
                if (_ice.DelayRelayControlFallback) Volatile.Write(ref _delayRelayControl, 1);
                (viewer.MigratedControlStream ?? throw new IOException("Direct control stream missing")).Dispose();
                var pending = viewer.ReadControl(handoffToken);
                while (viewer.UsesMigratedDirectControl && !pending.IsCompleted) await Task.Delay(10, handoffToken);
                await viewer.WriteControl(new("ping-v2", Sequence: relayPing), handoffToken);
                var reply = await pending;
                while (reply.Kind != "pong-v2" || reply.Sequence != relayPing) reply = await viewer.ReadControl(handoffToken);
                double relayResponseMs = Stopwatch.GetElapsedTime(cutAt).TotalMilliseconds;
                Volatile.Write(ref _delayRelayControl, 0);
                if (_ice.DelayRelayControlFallback)
                {
                    if (relayResponseMs < 2 * RelayControlDelayMs || _delayedViewerWrites == 0 || _delayedHostWrites == 0)
                        throw new IOException("Control recovered before the injected Relay round-trip delay");
                    Console.WriteLine($"PASS original Relay control recovered with {RelayControlDelayMs} ms per directional message write " +
                        $"(Viewer writes={_delayedViewerWrites}, Host writes={_delayedHostWrites})");
                }
                if (viewer.ReadSessionPaths().Control != SessionPath.Relay || !ReferenceEquals(videoBefore, viewer.Video) ||
                    !ReferenceEquals(fileBefore, viewer.Data) || (await viewer.Video.Read(handoffToken)).Sequence <= frame.Sequence)
                    throw new IOException("Direct control loss did not restore the original Relay control session");
                Console.WriteLine("PASS active Relay control migrated to pinned direct TCP, then recovered on the original Relay stream with video and files intact");
                if (_ice.ControlIdleSoak)
                    Console.WriteLine("PASS migrated direct control preserved the original Relay after 35 seconds under a 30-second Relay idle timeout");
                Console.WriteLine("ADAPTIVE_CONTROL_SAMPLE " + JsonSerializer.Serialize(new
                {
                    Scenario = "direct-control-migration",
                    ApprovalToFirstFrameMs = Stopwatch.GetElapsedTime(state.ApprovedAt, state.FirstFrameAt).TotalMilliseconds,
                    FirstFrameToDirectControlMs = state.FirstFrameToDirectControlMs,
                    DirectCutToRelayPongMs = relayResponseMs
                }));
                return false;
            }

            if (_ice?.SameSessionControlFallback == true)
            {
                long controlSequence = 5;
                async Task CheckPong(CancellationToken token)
                {
                    long sequence = ++controlSequence;
                    await viewer.WriteControl(new("ping-v2", Sequence: sequence), token);
                    while (await viewer.ReadControl(token) is not { Kind: "pong-v2" } pong || pong.Sequence != sequence) { }
                }
                if (_ice.ControlIdleSoak)
                {
                    await CheckPong(_ct);
                    long heldAt = Stopwatch.GetTimestamp();
                    long lastPingAt = heldAt;
                    do
                    {
                        await viewer.Video.Read(_ct);
                        long now = Stopwatch.GetTimestamp();
                        if (Stopwatch.GetElapsedTime(lastPingAt, now) < TimeSpan.FromSeconds(5)) continue;
                        await CheckPong(_ct);
                        lastPingAt = now;
                    } while (Stopwatch.GetElapsedTime(heldAt) < TimeSpan.FromSeconds(35));
                    if (!viewer.ControlUsesQuic || viewer.Video.TransportName != "UDP")
                        throw new IOException("The original control or video switched early during the idle standby test");
                }
                using var handoffDeadline = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                handoffDeadline.CancelAfter(TimeSpan.FromSeconds(8));
                var handoffToken = handoffDeadline.Token;
                await viewer.WriteControl(InputProtocol.Encode(new("key", VirtualKey: 65, ScanCode: 30), ++controlSequence, frame.DisplayGeneration), handoffToken);
                await viewer.WriteControl(InputProtocol.Encode(new("button", Button: 1), ++controlSequence, frame.DisplayGeneration), handoffToken);
                await CheckPong(handoffToken);
                var originalVideo = viewer.Video;
                viewer.Control.Dispose();
                var pending = viewer.ReadControl(handoffToken);
                while (viewer.ControlUsesQuic && !pending.IsCompleted) await Task.Delay(10, handoffToken);
                long handoffPing = ++controlSequence;
                await viewer.WriteControl(new("ping-v2", Sequence: handoffPing), handoffToken);
                var response = await pending;
                while (response.Kind != "pong-v2" || response.Sequence != handoffPing) response = await viewer.ReadControl(handoffToken);
                var continued = await viewer.Video.Read(handoffToken);
                if (viewer.ControlUsesQuic || !ReferenceEquals(viewer.Video, originalVideo) || continued.Sequence <= frame.Sequence ||
                    viewer.ReadSessionPaths() != new SessionPaths(SessionPath.PeerQuic, SessionPath.Relay))
                    throw new IOException("Control fallback did not retain the same QUIC video session");
                Console.WriteLine("PASS failed QUIC control moves to the original pinned Relay TLS while the same QUIC video stream continues");
                if (_ice.ControlIdleSoak)
                {
                    Console.WriteLine("PASS original TLS control survived a 35-second standby under a 30-second Relay idle timeout");
                    _ice.CutUdp!();
                    MediaFrame relayFrame;
                    do { relayFrame = await viewer.Video.Read(handoffToken); }
                    while (viewer.Video.TransportName == "UDP");
                    if (!relayFrame.KeyFrame || viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
                        throw new IOException("The idle video standby did not deliver a Relay key frame after loss of ICE");
                    await CheckPong(handoffToken);
                    Console.WriteLine("PASS the idle TLS video standby also restores a key frame without losing the recovered control path");
                }
                return false;
            }

            if (viewer.ControlUsesQuic)
            {
                using var fallback = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                fallback.CancelAfter(TimeSpan.FromSeconds(8));
                await Wire.Write(viewer.Media!, QuicRecoveryProtocol.Fallback(0), fallback.Token);
                do { await viewer.Video.Read(fallback.Token); }
                while (viewer.Video.TransportName == "UDP");
                await Wire.Write(viewer.Control, new Packet("ping-v2", 6), fallback.Token);
                while (await Wire.Read(viewer.Control, fallback.Token) is not { Kind: "pong-v2", Sequence: 6 }) { }
                Console.WriteLine("PASS video-only TCP fallback keeps the healthy QUIC control stream responsive");
                await Wire.Write(viewer.Control, InputProtocol.Encode(new("key", VirtualKey: 65, ScanCode: 30), 7, frame.DisplayGeneration), fallback.Token);
                await Wire.Write(viewer.Control, InputProtocol.Encode(new("button", Button: 1), 8, frame.DisplayGeneration), fallback.Token);
                await Wire.Write(viewer.Control, new Packet("ping-v2", 9), fallback.Token);
                while (await Wire.Read(viewer.Control, fallback.Token) is not { Kind: "pong-v2", Sequence: 9 }) { }
            }
            return false;
        }

        private async Task VerifyScalingFallbackAndInterruptedTcpUploadAsync(
            SessionClient viewer, DeviceRelayTransport transport, FileTransferClient files, MediaFrame frame,
            PrimarySessionState state, Packet? rejectedUpgrade, bool sameSessionFileRecovery, bool interruptTcpUpload,
            byte[]? interruptedPayload, MemoryStream? interruptedUpload, TransferResumeState resume)
        {
            if (_ice is null)
            {
                if (!viewer.SupportsVideoScaling || viewer.VideoSettings is not { } current)
                    throw new IOException("Host did not negotiate scaling for the Relay fixture");
                var request = current with { MaximumHeight = 720 };
                await Wire.Write(viewer.Control, new Packet(VideoSettingsProtocol.RequestKind, 5,
                    VideoVersion: VideoSettingsProtocol.Version, VideoSettings: request), _ct);
                MediaFrame scaledFrame;
                do { scaledFrame = await viewer.Video.Read(_ct); }
                while (scaledFrame.VideoGeneration == current.Generation);
                var size = VideoSettingsProtocol.EncodedSize(frame.Width, frame.Height, 720);
                if ((scaledFrame.Width, scaledFrame.Height) != size || size == (frame.Width, frame.Height) ||
                    !scaledFrame.KeyFrame || scaledFrame.DisplayGeneration != frame.DisplayGeneration)
                    throw new IOException("Resolution change did not publish a scaled keyframe on the same display");
                Packet statePacket;
                do { statePacket = await Wire.Read(viewer.Control, _ct); }
                while (statePacket.Kind != VideoSettingsProtocol.StateKind);
                if (statePacket.Sequence != 5 || statePacket.VideoSettings != request with { Generation = scaledFrame.VideoGeneration })
                    throw new IOException("Resolution change did not acknowledge the scaled video generation");
                Console.WriteLine(_relayOnly
                    ? "PASS Host scales the encoded frame and retains display geometry over TCP Relay video"
                    : "PASS Host scales the encoded frame and retains display geometry over direct TCP video with Relay control");
            }
            if (viewer.UsesDirectTcpVideo)
            {
                var recovery = ConnectionRecovery.EvaluateTransportFailure(new EndOfStreamException("Simulated direct video path loss"),
                    viewer.VerifiedFingerprint == _fingerprint, viewer.RequiresTcpRecovery, recoveringNetwork: false, usesRelay: true);
                if (recovery is not { Retry: true, ForceTcp: true, RecoveringNetwork: true })
                    throw new IOException("Direct TCP video loss did not select Relay-only reconnect");
                state.ReplacementNetwork = recovery.ForceTcp ? NetworkMode.Tcp : NetworkMode.Auto;
                Console.WriteLine("PASS simulated direct TCP video loss selects Relay-only recovery");
                if (_ice is null)
                {
                    var controlBefore = viewer.Control;
                    long videoAtFallback = transport.VideoRelayReceivedBytes;
                    (viewer.DirectVideoStream ?? throw new IOException("Direct TCP video did not negotiate Relay standby")).Dispose();
                    MediaFrame recovered;
                    do { recovered = await viewer.Video.Read(_ct); } while (viewer.UsesDirectTcpVideo);
                    if (!recovered.KeyFrame || !ReferenceEquals(controlBefore, viewer.Control) ||
                        viewer.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay) ||
                        viewer.VideoFallback != TcpVideoFallbackProtocol.Reason ||
                        transport.VideoRelayReceivedBytes <= videoAtFallback)
                        throw new IOException($"Direct video fallback mismatch: keyframe={recovered.KeyFrame}, codec={recovered.Codec}, " +
                            $"same_control={ReferenceEquals(controlBefore, viewer.Control)}, paths={viewer.ReadSessionPaths()}, " +
                            $"reason={viewer.VideoFallback}, relay_delta={transport.VideoRelayReceivedBytes - videoAtFallback}");
                    await Wire.Write(viewer.Control, new("ping-v2", Sequence: 15), _ct);
                    while (await Wire.Read(viewer.Control, _ct) is not { Kind: "pong-v2", Sequence: 15 }) { }
                    Console.WriteLine("PASS direct TCP video interruption restores a keyframe over Relay without reconnecting or replacing control");
                }
            }
            if (rejectedUpgrade is not null)
            {
                var settle = Stopwatch.StartNew();
                while (settle.Elapsed < TimeSpan.FromSeconds(3)) await viewer.Video.Read(_ct);
                await Wire.Write(viewer.Control, QuicRecoveryProtocol.Result(rejectedUpgrade.Sequence, 0), _ct);
                await Wire.Write(viewer.Control, new("ping-v2", Sequence: 15), _ct);
                using var pingDeadline = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                pingDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                while (await Wire.Read(viewer.Control, pingDeadline.Token) is not { Kind: "pong-v2", Sequence: 15 }) { }
                Console.WriteLine("PASS late result for a completed ICE attempt leaves the authenticated control session active");
            }
            if (interruptTcpUpload)
            {
                using var stopVideoDrain = CancellationTokenSource.CreateLinkedTokenSource(_ct);
                async Task DrainFallbackVideo()
                {
                    try { while (true) await viewer.Video.Read(stopVideoDrain.Token); }
                    catch (OperationCanceledException) when (stopVideoDrain.IsCancellationRequested) { }
                }
                var videoDrain = sameSessionFileRecovery || viewer.DirectVideoStream is not null && !viewer.UsesDirectTcpVideo
                    ? DrainFallbackVideo() : Task.CompletedTask;
                var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var interrupted = new TaskCompletionSource<IOException>(TaskCreationOptions.RunContinuationsAsynchronously);
                files.TransportInterrupted += error => interrupted.TrySetResult(error);
                var upload = files.Upload("resumed.bin", interruptedUpload!, false, _ct, resume: resume,
                    progress: sample => { if (sample.Completed >= 128 * 1024) partial.TrySetResult(); });
                if (await Task.WhenAny(partial.Task, upload).WaitAsync(_ct) == upload)
                {
                    await upload;
                    throw new IOException("TCP upload completed before the route interruption");
                }
                if (viewer.FileUsesDirectTcp) viewer.Data!.Dispose();
                else await StopBridgeAsync();
                try
                {
                    await upload.WaitAsync(_ct);
                    throw new InvalidOperationException("Interrupted TCP upload unexpectedly completed");
                }
                catch (IOException) when (resume.Available) { }
                if (viewer.FileUsesDirectTcp)
                {
                    var failure = await interrupted.Task.WaitAsync(_ct);
                    if (sameSessionFileRecovery)
                    {
                        var oldControl = viewer.Control;
                        var oldVideo = viewer.Video;
                        Packet offer;
                        do { offer = await Wire.Read(oldControl, _ct); }
                        while (offer.Kind != FileRecoveryProtocol.OfferKind);
                        var stream = await viewer.ReattachFile(offer, _ct);
                        try
                        {
                            await viewer.ReattachFile(offer, _ct);
                            throw new IOException("A file recovery offer could be replayed");
                        }
                        catch (AuthenticationException) { }
                        await using var replacementFiles = new FileTransferClient(stream, _ct, supportsResume: true);
                        await replacementFiles.Upload("resumed.bin", interruptedUpload!, false, _ct, resume: resume);
                        await using var written = File.OpenRead(Path.Combine(_root, "resumed.bin"));
                        if (resume.LastStartOffset is <= 0 || resume.LastStartOffset >= interruptedUpload!.Length ||
                            !(await SHA256.HashDataAsync(written, _ct)).SequenceEqual(SHA256.HashData(interruptedPayload!)) ||
                            !ReferenceEquals(viewer.Control, oldControl) || !ReferenceEquals(viewer.Video, oldVideo) ||
                            viewer.FilePath != SessionPath.Relay || videoDrain.IsCompleted)
                            throw new IOException("File recovery did not preserve the session and verified file prefix");
                        Console.WriteLine($"PASS file reattached through Relay and resumed at byte {resume.LastStartOffset} with matching SHA-256 and the original video and control");
                    }
                    else
                    {
                        var recovery = ConnectionRecovery.EvaluateTransportFailure(failure, viewer.VerifiedFingerprint == _fingerprint,
                            viewer.RequiresTcpRecovery, recoveringNetwork: false, usesRelay: true);
                        if (recovery is not { Retry: true, ForceTcp: true, RecoveringNetwork: true })
                            throw new IOException("A direct file-only transport interruption did not select TCP recovery");
                    }
                    await Wire.Write(viewer.Control, new("ping-v2", Sequence: 16), _ct);
                    try { while (await Wire.Read(viewer.Control, _ct) is not { Kind: "pong-v2", Sequence: 16 }) { } }
                    catch (IOException error)
                    {
                        await EventAsync("session-ended");
                        throw new IOException($"Relay control closed after the direct file interruption. {_hostSessionEnd}", error);
                    }
                    await stopVideoDrain.CancelAsync();
                    await videoDrain;
                    await StopBridgeAsync();
                    if (!sameSessionFileRecovery)
                        Console.WriteLine("PASS an isolated direct file channel failure requests TCP recovery while Relay control responds");
                }
            }
            else await StopBridgeAsync();
        }

        private async Task VerifyPathCacheAndReconnectAsync(
            SessionClient viewer, PrimarySessionState state, ApprovedDirectPathCache? pathCache,
            CandidateClock candidateClock, Guid profile, bool sameSessionFileRecovery,
            byte[]? interruptedPayload, MemoryStream? interruptedUpload, TransferResumeState resume, bool tcpReconnect)
        {
            if (pathCache is not null)
            {
                if (pathCache.Read(profile, _fingerprint).Endpoint != new ConnectionEndpoint(_endpoint.Address.ToString(), _endpoint.Port))
                    throw new IOException("Successfully bound direct video did not populate the approved path cache");
                candidateClock.Advance(TimeSpan.FromMinutes(4));
                using var offlineDirectory = new DeviceRelayTransport(_route);
                using var offline = new SessionClient
                {
                    PathPreference = ConnectionPathPreference.DirectOnly,
                    Transport = offlineDirectory,
                    DirectPathCache = pathCache,
                    DeviceProfileId = profile,
                    OpenDeviceKey = () => ECDsa.Create(_viewerKey.ExportParameters(true))
                };
                var offlineConnect = offline.ConnectWithPassword(_route.DeviceId, 48200, _fingerprint, _user, _password,
                    (_, _) => throw new IOException("Cached path requested fresh trust"), _ct);
                var request = await EventAsync("approval-request");
                await SendAsync("APPROVE " + request.GetProperty("sessionId").GetString());
                await offlineConnect;
                if (offline.DirectControlEndpoint?.Port != _endpoint.Port || (await offline.Video.Read(_ct)).Data.Length == 0)
                    throw new IOException("The approved path did not establish direct control and video without the directory");
                candidateClock.Advance(TimeSpan.FromMinutes(1));
                if (pathCache.Find(profile, _fingerprint) != offline.DirectControlEndpoint)
                    throw new IOException("The authorized offline direct session did not refresh its verified endpoint");
                offline.Dispose();
                await EventAsync("session-ended");
                await EventAsync("listening");
                Console.WriteLine("PASS approved direct video path enables a later direct session with no directory or Relay");
                Console.WriteLine("PASS authorized offline direct session refreshes its identity-bound candidate lifetime");

                var specifiedEndpoint = new ConnectionEndpoint(_endpoint.Address.ToString(), _endpoint.Port);
                await VerifySpecifiedPathAsync(specifiedEndpoint, reconnectOnly: false);
                await VerifySpecifiedPathAsync(specifiedEndpoint, reconnectOnly: true);
                Console.WriteLine("PASS specified endpoint carries approved pinned video, control and attachments through a TCP reconnect with the directory offline");
            }

            await StartBridgeAsync();
            var unavailableAlias = _route with { DeviceId = _route.DeviceId == "100000000" ? "100000001" : "100000000" };
            var wrongDirectoryPin = unavailableAlias with { Directory = _settings with { CertificateSha256 = new string('A', 64) } };
            using (var refused = new DeviceRelayTransport(wrongDirectoryPin, [_route]))
            {
                try
                {
                    var wronglyOpened = await refused.OpenAsync(_route.DeviceId, 48200, SessionStreamKind.Control, _ct);
                    wronglyOpened.Stream.Dispose();
                    throw new IOException("Directory alias selection ignored an authentication failure");
                }
                catch (AuthenticationException) { }
            }
            using (var newTransport = new DeviceRelayTransport(unavailableAlias, [_route]))
            using (var recovered = new SessionClient
            {
                Transport = newTransport,
                PathPreference = pathCache is null ? ConnectionPathPreference.Automatic : ConnectionPathPreference.RelayOnly,
                Network = pathCache is null ? state.ReplacementNetwork : NetworkMode.Auto,
                OpenIceVideo = pathCache is null ? null : _ => throw new InvalidOperationException("Relay-only attempted ICE"),
                ConnectQuic = pathCache is null ? null : (_, _) => throw new InvalidOperationException("Relay-only attempted QUIC"),
                DirectPathCache = pathCache,
                DeviceProfileId = profile,
                OpenDeviceKey = () => ECDsa.Create(_viewerKey.ExportParameters(true))
            })
            {
                var reconnect = recovered.ConnectWithPassword(_route.DeviceId, 48200, _fingerprint, _user, _password,
                    (_, _) => throw new IOException("Pinned recovery requested fresh trust"), _ct, reconnectOnly: true);
                var request = await EventAsync("approval-request");
                if (!request.GetProperty("reconnectOnly").GetBoolean() ||
                    request.GetProperty("deviceFingerprint").GetString() != DeviceIdentity.Fingerprint(_viewerKey))
                    throw new IOException("Recovery changed device identity or allowed fresh approval");
                await SendAsync("APPROVE " + request.GetProperty("sessionId").GetString());
                await reconnect;
                if (newTransport.Target != _route || _ice is null && recovered.RelayMediaOrigin != _route.Directory.Origin)
                    throw new IOException("Unavailable primary directory did not select the identity-bound alias");
                if (recovered.DirectControlEndpoint is not null || recovered.UsesDirectTcpVideo ||
                    recovered.Video.TransportName != "TCP/TLS" || (await recovered.Video.Read(_ct)).Data.Length == 0)
                    throw new IOException("Replacement Relay route did not resume video");
                if (recovered.ControlUsesQuic || recovered.Data is null || recovered.ClipboardData is null || recovered.AudioData is null)
                    throw new IOException("Replacement Relay route did not reattach all permitted channels");
                if (recovered.FilePath != SessionPath.Relay || recovered.ClipboardPath != SessionPath.Relay || recovered.AudioPath != SessionPath.Relay)
                    throw new IOException("Replacement session statistics did not report the restored Relay routes");
                if (pathCache is not null && recovered.ReadSessionPaths() != new SessionPaths(SessionPath.Relay, SessionPath.Relay))
                    throw new IOException("Relay-only recovery selected a cached direct video or control path");
                Console.WriteLine("PASS unavailable primary directory uses the same-pinned alias for control and attachments");
                await Wire.Write(recovered.Control, new Packet("ping-v2", 1), _ct);
                while (await Wire.Read(recovered.Control, _ct) is not { Kind: "pong-v2", Sequence: 1 }) { }
                if (interruptedUpload is not null && !sameSessionFileRecovery)
                {
                    if (!recovered.SupportsFileResume || recovered.FileScope != viewer.FileScope || recovered.FileUsesQuic)
                        throw new IOException("TCP Relay reconnect did not preserve the authorized file scope");
                    await using var replacementFiles = new FileTransferClient(recovered.Data, _ct, supportsResume: true);
                    await replacementFiles.Upload("resumed.bin", interruptedUpload, false, _ct, resume: resume);
                    await using var written = File.OpenRead(Path.Combine(_root, "resumed.bin"));
                    if (resume.LastStartOffset <= 0 || resume.LastStartOffset >= interruptedUpload.Length ||
                        !(await SHA256.HashDataAsync(written, _ct)).SequenceEqual(SHA256.HashData(interruptedPayload!)))
                        throw new IOException("TCP Relay did not resume the partial upload with a matching SHA-256");
                    string previousPath = viewer.FileUsesQuic ? "QUIC" : viewer.FileUsesDirectTcp ? "direct TCP" : "Relay";
                    Console.WriteLine($"PASS interrupted {previousPath} upload resumes via TCP Relay at byte {resume.LastStartOffset} with matching SHA-256");
                }
                Console.WriteLine("PASS simulated route loss rebuilds a fresh Relay group with the same pinned Host and reconnect-only device proof");
            }

            await StopAndVerifyProcessAsync();
            if (_ice?.InterruptHostProbe == true && !_hostIceCancelled &&
                !(await _process.StandardOutput.ReadToEndAsync(_ct)).Contains("ice_recovery_probe result=network-changed", StringComparison.Ordinal))
                throw new IOException("Host did not observe the injected ICE network change");
            if (_ice is { BackgroundRecovery: true })
                Console.WriteLine("ADAPTIVE_SAMPLE " + JsonSerializer.Serialize(new
                {
                    Scenario = _ice.StartWithDirectTcp ? "direct-tcp-then-ice" : _ice.InterruptHostProbe ? "network-change" : tcpReconnect ? "tcp-reconnect" : _ice.ValidateRecovered is not null ?
                        (_ice.CutUdp is null ? "background-upgrade-delay-loss" : "background-upgrade-delay") :
                        _ice.ExpectUdp ? "background-upgrade" : _ice.FailQuicAfterNomination ? "quic-attachment-failed" : "nomination-rejected",
                    ApprovalToFirstFrameMs = Stopwatch.GetElapsedTime(state.ApprovedAt, state.FirstFrameAt).TotalMilliseconds,
                    FirstFrameToUpgradeMs = state.UpgradeMs,
                    CutToFallbackMs = state.FallbackMs,
                    DirectCutToRelayMs = state.DirectToRelayMs,
                    RelayFrameToUpgradeMs = state.RelayToUpgradeMs,
                    ViewerFallbackReason = state.ViewerFallbackReason,
                    HostFallbackReason = state.HostFallbackReason,
                    RelayVideoBytesAtUpgrade = state.RelayVideoBytesAtUpgrade,
                    RelayVideoBytesDuringUpgrade = state.RelayVideoBytesDuringUpgrade
                }));
            Console.WriteLine("PASS real synthetic Windows Host through device ID and Relay: first approval, password/device proof, inner TLS, video, input, file, clipboard, audio, disconnect");
            if (_ice is { BackgroundRecovery: false, StandbyUnavailable: false, SameSessionFileRecovery: false,
                    MoveControlToDirectTcp: false, DropDirectControlBinding: false, MeasureRelayControlBaseline: false,
                    ExpectLegacyControl: false })
                Console.WriteLine(_ice.ExpectUdp
                    ? "PASS ICE-nominated peer carries certificate-pinned QUIC video with " + (viewer.ControlUsesQuic ? "QUIC" : "Relay") + " control"
                    : "PASS ICE nomination timeout falls back to Relay video within the same approved session");
        }

        private async Task VerifySpecifiedPathAsync(ConnectionEndpoint specifiedEndpoint, bool reconnectOnly)
        {
            using var specified = new SessionClient
            {
                PathPreference = ConnectionPathPreference.SpecifiedDirect,
                RequiredDirectEndpoint = specifiedEndpoint,
                Transport = new OfflineDirectoryTransport(),
                Network = reconnectOnly ? NetworkMode.Tcp : NetworkMode.Auto,
                OpenDeviceKey = () => ECDsa.Create(_viewerKey.ExportParameters(true))
            };
            var specifiedConnect = specified.ConnectWithPassword(_route.DeviceId, 48200, _fingerprint, _user, _password,
                (_, _) => throw new IOException("Specified path requested fresh trust"), _ct, reconnectOnly: reconnectOnly);
            var specifiedApproval = await EventAsync("approval-request");
            if (specifiedApproval.GetProperty("reconnectOnly").GetBoolean() != reconnectOnly ||
                specifiedApproval.GetProperty("deviceFingerprint").GetString() != DeviceIdentity.Fingerprint(_viewerKey))
                throw new IOException("Specified path changed the Viewer device proof or reconnect mode");
            await SendAsync("APPROVE " + specifiedApproval.GetProperty("sessionId").GetString());
            await specifiedConnect;
            if (specified.DirectControlEndpoint != specifiedEndpoint || specified.ReadSessionPaths() != new SessionPaths(SessionPath.DirectTcp, SessionPath.DirectTcp) ||
                specified.FilePath != SessionPath.DirectTcp || specified.ClipboardPath != SessionPath.DirectTcp || specified.AudioPath != SessionPath.DirectTcp ||
                (await specified.Video.Read(_ct)).Data.Length == 0)
                throw new IOException("The specified pinned endpoint did not carry video, control and all permitted attachments");
            await Wire.Write(specified.Control, new("ping-v2", Sequence: 1), _ct);
            while (await Wire.Read(specified.Control, _ct) is not { Kind: "pong-v2", Sequence: 1 }) { }
            specified.Dispose();
            await EventAsync("session-ended");
            await EventAsync("listening");
        }
    }
}
