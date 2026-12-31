using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Threading.Channels;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Session;
using RelaxDesk.Session.Rdp;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Clipboard;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    private sealed partial class SessionRunner
    {
        private VideoWriteBarrier.InitialStandby? _initialStandby;

        private bool WaitingForInitialDisplay()
        {
            if (Volatile.Read(ref _initialStandby) is not { } wait) return false;
            var display = _displays!.Switch;
            if (wait.Waiting(Environment.TickCount64, display.Generation, display.Ready,
                    display.Pending is not null || _video?.Pending is not null ||
                    Volatile.Read(ref _forceKeyFrame) != 0 || Volatile.Read(ref _recoveryVideo) is not null ||
                    Volatile.Read(ref _replacement) is not null))
                return true;
            Interlocked.CompareExchange(ref _initialStandby, null, wait);
            return false;
        }

        private async Task RunSessionAsync()
        {
            _controlTraffic = new TrafficAccountingStream(_quicControl ?? control, leaveOpen: _quicControl is null, sharedCounters: _controlCounters);
            _directControlReady = _prepareDirectControl
                ? new TaskCompletionSource<DirectControlMigration?>(TaskCreationOptions.RunContinuationsAsynchronously) : null;

            var data = _dataConnection?.Stream;
            var clipboardData = _clipboardConnection?.Stream;
            var audioData = _audioConnection?.Stream;
            _dataTraffic = data is null ? null : new TrafficAccountingStream(data, sharedCounters: _fileCounters);
            _clipboardTraffic = clipboardData is null ? null : new TrafficAccountingStream(clipboardData, sharedCounters: _clipboardCounters);
            _audioTraffic = audioData is null ? null : new TrafficAccountingStream(audioData, sharedCounters: _audioCounters);

            _gate.Approve(_features, hello.InputVersion, _displayVersion, hello.VideoVersion, videoScaling: _videoScaling, allowTextMode: _supportsTextInjectionPolicy);
            _controlWrite = new SemaphoreSlim(1);
            _audioLifetime = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
            var audioWorker = _audioTicket is null ? Task.CompletedTask : Task.Run(RunAudioWorkerAsync);

            _clipboardBudget.Reset(20 * 1024 * 1024);
            _clipboardPullClient = _clipboardPullConnection is null ? null :
                new FileTransferClient(_clipboardPullConnection.Stream, _session.Token, maximumBytesPerSecond: 20 * 1024 * 1024);
            _remoteFiles = _clipboardPullClient is null ? null :
                new ClipboardFilePull(_clipboardPullClient, _gate, _session.Token, HostSessionLog.Write);
            _fileSession = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
            var fileWorker = _dataTraffic is null ? Task.CompletedTask : Task.Run(RunFileWorkerAsync, _session.Token);

            _clipboardLifetime = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
            _microphoneAdmission = _microphoneFixture ? new MicrophoneAdmission() : HostMicrophoneDriver.Admission;
            _fixtureMicrophoneRouter = _microphoneFixture ? attachments ?? new AttachmentRouter() : null;
            _fixtureMicrophoneTarget = _microphoneFixture ? new MicrophoneScope(Guid.NewGuid(), 1, "S-1-5-21-1-2-3-1001", 1) : null;
            Task fixtureMicrophoneRouting = _microphoneFixture && attachments is null ? RouteFixtureMicrophoneAsync() : Task.CompletedTask;
            _displayRouter = _fixtureDisplays ? new AttachmentRouter() : attachments;
            Task fixtureDisplayRouting = _fixtureDisplays ? RouteFixtureDisplayAsync() : Task.CompletedTask;

            _richClipboard = _lockedConsole ? null : new ClipboardContentSession(
                _clipboardTraffic ?? throw new InvalidDataException("Current clipboard channel missing"),
                CreateRichClipboard, _gate, _clipboardLifetime.Token, HostSessionLog.Write,
                pollMilliseconds: _remoteFiles is null ? 250 : 20, receiveFiles: _remoteFiles is not null,
                reattach: _clipboardRecovery ? ReattachClipboardAsync : null, delayedImages: _delayedClipboardImages,
                textWrites: _clipboardTextWrite ? ClipboardWriteRole.Host : ClipboardWriteRole.Disabled);
            var clipboardSender = Task.Run(async () =>
            {
                if (_richClipboard is not null) await _richClipboard.Completion;
                if (!_session.IsCancellationRequested)
                    foreach (string feature in _features.Where(SessionCapabilities.IsClipboard))
                        await WriteControlAsync(new("component-unavailable-v5", Features: [feature]));
                await Task.Delay(Timeout.Infinite, _session.Token);
            }, _session.Token);

            _replacementOwner = new ReplacementOwner();
            _initialUdpLifetime = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
            _adaptation = _quicBudget == 0 ? null : new QuicBitrateController();
            _pauseClock = backend == "test-desktop-pause-expiry" ? new TestDesktopPauseClock() : null;
            _desktopPause = new DesktopElevationPause(_pauseClock);
            _simulatedPause = backend == "test-desktop-pause" || _pauseClock is not null;

            if (_displaySelection is not null)
                HostSessionLog.Write($"capture_display device={_displaySelection.Device} x={_displaySelection.Bounds.X} y={_displaySelection.Bounds.Y} width={_displaySelection.Bounds.Width} height={_displaySelection.Bounds.Height} compatibility_gdi={_displaySelection.RequiresGdi}");

            _inputDesktop = elevated is not null ? null :
                _synthetic ? InputContracts.CreateLoopbackSession() : new WindowsInputSession(() => _inputTarget ?? _displays?.Active ?? _displaySelection!, cachePointerGeometry: true);

            if (_offerControlFallback && _quicControl is not null)
                _controlFallback = new(_controlTraffic, new TrafficAccountingStream(control, leaveOpen: true, sharedCounters: _controlCounters),
                    host: true, _session.Token, ReleaseControlInput, keepStandbyAlive: _offerControlKeepAlive);
            if (_recoverQuicControl)
                _quicRecoveryControl = new(_controlFallback is null ? _controlTraffic :
                    new TrafficAccountingStream(control, leaveOpen: true, sharedCounters: _controlCounters), null, host: true, _session.Token, ReleaseControlInput,
                    preserveInputOnPromotion: true, promotionCommitted: () => HostSessionLog.Write("quic_control_recovery result=committed"),
                    initialChannel: _controlFallback);

            _elevatedDisplay = _displaySelection?.Device;
            _canForwardInput = () => _gate.InputAuthorized && !_desktopPause.IsPaused;
            _desktopBinding = elevated?.Desktop is { } initialDesktop
                ? new(initialDesktop.Epoch, _displays!.Switch.Generation) : null;

            var input = Task.Run(RunControlLoopAsync, _session.Token);
            _pointerQueue = _pointerSync ? new LatestQueue<PointerObservation>(8) : null;
            var pointerSender = _pointerQueue is null ? Task.Delay(Timeout.Infinite, _session.Token) : Task.Run(RunPointerSenderAsync, _session.Token);
            _encoderStatusQueue = hello.RequestEncoderStatus ? new LatestQueue<Packet>(4) : null;
            var encoderStatusSender = _encoderStatusQueue is null ? Task.Delay(Timeout.Infinite, _session.Token) : Task.Run(RunEncoderStatusSenderAsync, _session.Token);

            _chromaPacer = _highChroma is null ? null : new ChromaCapturePacer();
            var producerOptions = new ProducerOptions(
                Queue: _queue,
                WaitForViewer: () => WaitingForInitialDisplay() || _relayWindow?.Wait(Interlocked.Read(ref _lastVideoWritten), Environment.TickCount64,
                    RelayFrameWindow.RecommendedWindow(Interlocked.Read(ref _lastSendMs))) == true,
                ReliableVideo: () => Volatile.Read(ref _activeRecovered) is null &&
                    (_quicBudget == 0 || Volatile.Read(ref _fallbackRequested) != 0),
                Backend: backend,
                Capabilities: _capabilities,
                RequestedKeyFrame: () => Interlocked.Exchange(ref _forceKeyFrame, 0) != 0,
                RefreshPending: () => Volatile.Read(ref _forceKeyFrame) != 0,
                PathChanging: () => Volatile.Read(ref _recoveryVideo) != Volatile.Read(ref _activeRecovered) ||
                    Volatile.Read(ref _replacement) is { } replacement && replacement != _videoChannel,
                LastWritten: () => Interlocked.Read(ref _lastVideoWritten),
                RecoveryAttempt: () => Volatile.Read(ref _recoveryVideo) is { Aborted: false } path ? path.Sequence : 0,
                PaceDatagrams: BlurLabScene(backend) is null || Environment.GetEnvironmentVariable("RD_VIDEO_LEGACY_QUEUE") != "1",
                Failed: (stage, frames, error) => { if (!_session.IsCancellationRequested) _failures.Record("capture-encode", stage, frames, error); },
                Cancellation: _session.Token,
                DisplaySelection: _displaySelection,
                Displays: _displays,
                DisplayChanged: (state, topology) => WriteControlAsync(new(topology ? "display-topology-v2" : "display-state-v2",
                    DisplayState: _resolution?.Advertise(state) ?? state)).GetAwaiter().GetResult(),
                ReleaseInput: ReleaseDisplayInput,
                CommonClock: _mediaClock || _audioTicket is not null,
                Video: _video,
                VideoChanged: state => WriteControlAsync(state).GetAwaiter().GetResult(),
                BitrateTarget: ceiling =>
                {
                    var recovered = Volatile.Read(ref _activeRecovered);
                    bool udpActive = recovered is not null || _quicBudget != 0 && Volatile.Read(ref _fallbackRequested) == 0;
                    var (target, queueOnly) = (recovered?.Adaptation ?? _adaptation)
                        ?.TargetWithCause(ceiling, standby: !udpActive) ?? (ceiling, false);
                    if (recovered is { RelayRate: > 0 })
                        target = (int)Math.Min(target, recovered.RelayRate * 8);
                    if (udpActive && _reservePredictionBitrate && _predictionBudget is 3 or 6)
                        target = Math.Max(VideoSettingsProtocol.MinimumBitrate, (int)((long)target * (100 - _predictionBudget) / 100));
                    return (target, queueOnly);
                },
                DesktopPause: _desktopPause,
                CompressPointer: hello.PointerBrotli == true,
                ServiceDesktop: elevated?.Desktop,
                DesktopChanged: (epoch, generation) => Volatile.Write(ref _desktopBinding, new(epoch, generation)),
                PointerUpdated: _pointerQueue is null ? null : item => _pointerQueue.Write(item),
                HighChroma: _highChroma,
                Hevc444: _hevc444,
                RequireBitrateTarget: _videoPolicy.MaximumBitrate is not null,
                EncoderPreference: hello.VideoProfile?.Encoder ?? VideoEncoderPreference.Auto,
                GopSeconds: hello.VideoProfile?.GopSeconds ?? 0,
                QsvIntraRefresh: hello.VideoProfile?.QsvIntraRefresh == true,
                RateControl: hello.VideoProfile?.RateControl ?? VideoRateControlPreference.Auto,
                QualityQp: hello.VideoProfile?.QualityQp ?? 0,
                CodecPriority: hello.VideoProfile?.CodecPriority ?? AutoCodecPriority.Av1HevcH264,
                EncoderPolicy: (_videoPolicy.ForceSoftwareEncoder ? EncoderPolicyApplied.SoftwareOnly : EncoderPolicyApplied.None) |
                    (_highChromaBlocked ? EncoderPolicyApplied.StandardChroma : EncoderPolicyApplied.None),
                ReportEncoder: _encoderStatusQueue is null ? null : packet => _encoderStatusQueue.Write(packet),
                ReportCaptureSize: hello.Capabilities?.Contains(VideoEncoderStatusProtocol.CaptureSizeCapability) == true,
                Watchdog: _producerWatch,
                ReportProgress: (captured, encoded) =>
                {
                    Interlocked.Exchange(ref _lastCaptured, captured);
                    Interlocked.Exchange(ref _lastEncoded, encoded);
                },
                ReportQueueWait: (elapsed, queued) =>
                {
                    Interlocked.Add(ref _captureBackpressureTicks, elapsed);
                    Interlocked.Add(ref _queueBackpressureTicks, queued);
                },
                ChromaPacer: _chromaPacer,
                AllowHdr: () => _hevcHdr && Volatile.Read(ref _disableHdr) == 0,
                DisableHevc: () => Volatile.Read(ref _disableHevc) != 0,
                DisableAv1: () => Volatile.Read(ref _disableAv1) != 0,
                ReadPauseRevision: () => Volatile.Read(ref _videoPauseRevision));
            var producer = Task.Factory.StartNew(() => Produce(producerOptions), _session.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var sender = Task.Run(RunMediaSenderAsync, _session.Token);

            var workers = new SessionWorkers(_failures, _session.Token);
            workers.Add("control-read", input);
            workers.Add("media-send", sender);
            workers.Add("capture-encode", producer);
            workers.Add("pointer-send", pointerSender);
            workers.Add("encoder-status-send", encoderStatusSender);
            workers.Add("clipboard-send", clipboardSender);
            workers.Add("windows-session", BuildSessionWatch());
            workers.Add("admin-input", WatchAdminAsync());
            workers.Add("tcp-media-fallback", WatchTcpFallbackAsync());
            workers.Add("producer-watch", WatchProducerAsync());
            workers.Add("udp-network-quality", WatchNetworkQualityAsync());
            workers.Add("udp-recovery", WatchQuicRecoveryAsync());
            workers.Add("local-desktop-transition", SimulateLocalElevationAsync());

            if (lease is not null) admission!.MarkReady(lease);
            var (workerName, first) = await workers.FirstCompleted();
            await ShutdownAsync(workers, workerName, first, fixtureDisplayRouting, fileWorker, audioWorker, fixtureMicrophoneRouting);
        }

        private void RetireInitialVideoPath()
        {
            if (_directTcpStandby) _mediaConnection?.Dispose();
            if (_quicControl is not null || _dataConnection is { Socket: null } ||
                _clipboardConnection is { Socket: null } || _clipboardPullConnection is { Socket: null } ||
                _audioConnection is { Socket: null } || _audioDatagrams is not null) return;
            _datagrams?.Dispose();
            _iceVideo?.Dispose();
        }

        private void AbortRecoveredPath(RecoveredPath? path, string? cause = null)
        {
            lock (_pathLock)
            {
                if (path is null || path.Aborted || !ReferenceEquals(_recoveryVideo, path)) return;
                path.Aborted = true;
                Volatile.Write(ref _hostFallbackReason, cause);
                Interlocked.CompareExchange(ref _activeRecovered, null, path);
                Interlocked.Exchange(ref _forceKeyFrame, 1);
            }
            HostSessionLog.Write($"media_transport=TCP/TLS fallback={cause ?? "udp-viewer-request"} recovered_sequence={path.Sequence}");
        }

        private void HandleFallback(long sequence)
        {
            lock (_pathLock)
            {
                if (sequence == 0)
                {
                    if (_directTcpStandby) RequestTcpFallback(TcpVideoFallbackProtocol.Reason);
                    else if (_quicBudget != 0) RequestTcpFallback(_adaptation?.UnderLoss == true ? "udp-persistent-loss" : null);
                    return;
                }
                if (_recoveryVideo is { } path && path.Sequence == sequence)
                    AbortRecoveredPath(path, path.Adaptation.UnderLoss ? "udp-recovered-persistent-loss" : null);
                else if (_currentProbe is { Cancelled: false } pending && pending.Attempt == sequence)
                {
                    pending.Cancelled = true;
                    // A failed candidate also waits for a fresh start on WSS.
                    // Never disturb a different active recovered path.
                    if (_recoveryVideo is null) Interlocked.Exchange(ref _forceKeyFrame, 1);
                }
            }
        }

        private void RequestTcpFallback(string? reason = null)
        {
            if (Interlocked.Exchange(ref _fallbackRequested, 1) != 0) return;
            // Release an in-flight fragment write as soon as the standby path is selected.
            if (_quicBudget != 0) _initialUdpLifetime!.Cancel();
            Volatile.Write(ref _hostFallbackReason, reason);
            Interlocked.Exchange(ref _forceKeyFrame, 1);
            HostSessionLog.Write($"media_transport=TCP/TLS fallback={reason ?? "udp-viewer-request"}");
        }

        private async Task<SslStream?> PrepareRecoveredControlAsync(WindowsQuicDatagrams candidate, Packet offer, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            SslStream? stream = null;
            try
            {
                candidate.EnableReliableStreams();
                stream = await AcceptQuicTls(candidate, QuicAttachment.ControlPriority, deadline.Token);
                var binding = await Wire.Read(stream, deadline.Token, 2048);
                if (binding != QuicRecoveryProtocol.ControlBind(offer))
                    throw new AuthenticationException("Invalid recovered QUIC control binding");
                await Wire.Write(stream, QuicRecoveryProtocol.ControlBound(offer.Sequence), deadline.Token);
                var bound = stream;
                stream = null;
                return bound;
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
            {
                HostSessionLog.Write($"quic_control_recovery result=unavailable type={error.GetType().Name}");
                return null;
            }
            finally { stream?.Dispose(); }
        }

        private async Task WatchQuicRecoveryAsync()
        {
            if (!_recoverVideo)
            {
                await Task.Delay(Timeout.Infinite, _session!.Token);
                return;
            }
            if (_iceRecovery || _directAfterTcpReconnect || _relayRecovery) await _firstFrameSent.Task.WaitAsync(_session!.Token);
            if (_directTcpStandby || _relayRecovery) await _firstStandbyFrameSent.Task.WaitAsync(_session!.Token);
            while (_quicBudget != 0 && Volatile.Read(ref _fallbackRequested) == 0)
                await Task.Delay(TimeSpan.FromMilliseconds(100), _session!.Token);

            long stableAttempt = 0;
            long nextRelay = 0, nextIce = 0;
            int relayFailures = 0;
            Task<Packet>? cancelledOffer = null;
            for (long attempt = 1; ; attempt++)
            {
                if (cancelledOffer is not null)
                {
                    // A legacy Viewer can still be finishing this offer. Do
                    // not overlap its nomination with the next offer.
                    try { await cancelledOffer.WaitAsync(TimeSpan.FromSeconds(_relayRecovery ? 7 : 50), _session!.Token); }
                    catch (TimeoutException) { }
                    Volatile.Write(ref _currentProbe, null);
                    cancelledOffer = null;
                }
                // An initial attachment failure has not switched away from
                // a live UDP path. Retry it sooner, then use the normal cooldown.
                bool relay = _relayRecovery && (!_iceRecovery || nextRelay < nextIce);
                if (!_relayRecovery && !_iceRecovery && !_directRecovery)
                {
                    await Task.Delay(Timeout.Infinite, _session!.Token);
                    return;
                }
                var interval = _relayRecovery
                    ? TimeSpan.FromMilliseconds(Math.Max(0, (relay ? nextRelay : nextIce) - Environment.TickCount64))
                    : _iceRecovery && attempt == 1 ? TimeSpan.Zero :
                    _quicBudget == 0 && attempt == 1 ? TimeSpan.FromSeconds(5) :
                    _recoverQuicControl && _directAfterTcpReconnect ? QuicRecoveryProtocol.DirectControlRetryInterval(attempt, Volatile.Read(ref _lastConfirmedRecoveryControl)) :
                    _iceRecovery ? QuicRecoveryProtocol.MinimumRetryInterval :
                    QuicRecoveryProtocol.VideoRetryInterval(attempt, stableAttempt);
                if (_relayRecovery && interval > TimeSpan.Zero)
                {
                    using var change = new IceAttemptNetworkWatch(_session!.Token);
                    try { await Task.Delay(interval, change.Token); }
                    catch (OperationCanceledException) when (!_session.IsCancellationRequested)
                    {
                        await Task.Delay(500, _session.Token);
                        nextRelay = nextIce = 0;
                        relay = !_iceRecovery;
                        relayFailures = 0;
                    }
                }
                else await Task.Delay(interval, _session!.Token);
                if (_relayRecovery && !relay) nextIce = Environment.TickCount64 + 15000;
                using var network = _iceRecovery && !relay ? new IceAttemptNetworkWatch(_session.Token) : null;
                using var round = relay ? CancellationTokenSource.CreateLinkedTokenSource(_session.Token) : null;
                var attemptToken = round?.Token ?? network?.Token ?? _session.Token;
                using var candidate = relay ? OpenRelayListener() : OpenDatagrams();
                if (candidate is null) continue;
                using var recoveryIce = _iceRecovery && !relay
                    ? LibjuiceIceVideoPath.TryOpen(AddressPreference.Parse(hello.AddressFamilyPreference), new IPEndPoint(IPAddress.Loopback, candidate.Port), diagnostic: HostSessionLog.Write, stunAttempt: attempt - 1,
                        outboundProbe: DiagnosticLogSetting.Host.Detailed
                            ? message => HostSessionLog.WriteSample($"{message} attempt={attempt}") : null)
                    : null;
                long relayRate = 0;
                RecoveryProbe? current = null;
                try
                {
                    string? description = recoveryIce is null ? null :
                        await IceVideoProtocol.GatherRecoveryDescription(recoveryIce, attemptToken,
                            message => HostSessionLog.Write($"{message} attempt={attempt}"));
                    if (!relay && _iceRecovery && description is null) continue;
                    attemptToken.ThrowIfCancellationRequested();
                    var recoveryTicket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(relay ? 20 : _iceRecovery ? 50 : 10));
                    current = new RecoveryProbe(attempt, relay);
                    Volatile.Write(ref _currentProbe, current);
                    Interlocked.Exchange(ref _lastRecoveryOffer, attempt);
                    var recoveryOffer = relay ? QuicRecoveryProtocol.RelayOffer(attempt, recoveryTicket.Value) :
                        description is null
                        ? QuicRecoveryProtocol.Offer(attempt, candidate.Port, recoveryTicket.Value)
                        : QuicRecoveryProtocol.IceOffer(attempt, candidate.Port, recoveryTicket.Value, description);
                    var relayProbe = relay ? new QuicDatagramAttachment.RelayProbe(attempt) : null;
                    round?.CancelAfter(TimeSpan.FromSeconds(16));
                    await WriteControlAsync(recoveryOffer);
                    if (relay)
                    {
                        using var registration = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                        registration.CancelAfter(RelayUdpProtocol.RegistrationLimit + TimeSpan.FromSeconds(1));
                        try
                        {
                            relayRate = await RelayProxyProtocol.Register(_relayProxy!, attempt, candidate.Port, registration.Token);
                            if (relayRate < 0) _relayRecovery = false;
                            if (relayRate <= 0)
                            {
                                HostSessionLog.Write(relayProbe!.Report(relayRate < 0 ? "unavailable" : "failed"));
                                continue;
                            }
                        }
                        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                            _relayRecovery = false;
                            HostSessionLog.Write(relayProbe!.Report(e is OperationCanceledException ? "timeout" : "ipc_failed"));
                            _relayProxy!.Dispose();
                            continue;
                        }
                    }
                    if (_synthetic && attempt == 1 && Environment.GetEnvironmentVariable("RELAXDESK_TEST_ICE_NETWORK_CHANGE") == "1")
                        network?.Cancel();
                    if (recoveryIce is not null && !await CompleteIceNominationAsync(recoveryIce, current, attemptToken))
                    {
                        if (_relayRecovery && !current.Result.Task.IsCompleted)
                        {
                            try { await current.Result.Task.WaitAsync(TimeSpan.FromSeconds(4), attemptToken); }
                            catch (TimeoutException) { throw new IOException("Missing ICE recovery result"); }
                        }
                        continue;
                    }

                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                    probe.CancelAfter(QuicDatagramAttachment.ProbeLimit + TimeSpan.FromSeconds(1));
                    int bound = 0;
                    try
                    {
                        bound = await QuicDatagramAttachment.Accept(candidate, recoveryTicket, probe.Token, relayProbe);
                        ApplyMediaDscp(candidate);
                    }
                    catch (Exception error) when (!attemptToken.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
                    {
                        if (relayProbe is not null)
                            HostSessionLog.Write(relayProbe.Report(error is OperationCanceledException ? "timeout" :
                                error is AuthenticationException ? "rejected" : "failed"));
                    }
                    using var recoveredControl = !relay && bound != 0 && _quicRecoveryControl is { CanStage: true }
                        ? await PrepareRecoveredControlAsync(candidate, recoveryOffer, attemptToken) : null;
                    try
                    {
                        var pending = current.Result.Task.WaitAsync(TimeSpan.FromSeconds(2), attemptToken);
                        if (relayProbe is not null && bound != 0)
                            await relayProbe.RepeatConfirmation(pending, probe.Token);
                        relayProbe?.Enter("result");
                        var result = await pending;
                        int budget = QuicRecoveryProtocol.ReadResult(result, attempt, bound, !relay && _recoverQuicControl);
                        if (relayProbe is not null)
                            HostSessionLog.Write(relayProbe.Report(budget != 0 ? "bound" : "declined"));
                        HostSessionLog.Write($"udp_recovery_probe budget={budget}");
                        if (budget != 0)
                        {
                            network?.Dispose();
                            attemptToken.ThrowIfCancellationRequested();

                            if (result.Code == 1 && recoveredControl is not null)
                            {
                                _quicRecoveryControl!.Stage(new TrafficAccountingStream(recoveredControl, sharedCounters: _controlCounters));
                                Volatile.Write(ref _preparedRecoveryControl, attempt);
                            }
                            candidate.SetVideoSendLimit(QuicBitrateController.InitialSendLimit);
                            var path = new RecoveredPath(candidate, new DatagramVideoChannel(budget,
                                candidate.SendVideoWithStallLimitAsync, candidate.ReceiveAsync, _displayVersion != 0, _video is not null,
                                recoveryDiagnostic: message => HostSessionLog.Write($"{message} attempt={attempt}"))
                                { KeyFrameRepair = _repairKeys, PredictionRepair = _predictionBudget > 0,
                                    PredictionBudgetPercent = _predictionBudget, StripedRepair = _striped }, budget, attempt, relayRate)
                            {
                                Adaptation = _adaptation?.CreateRecoveryController() ?? new QuicBitrateController()
                            };
                            lock (_pathLock)
                            {
                                if (current.Cancelled || current != _currentProbe) continue;
                                Volatile.Write(ref _hostFallbackReason, null);
                                Volatile.Write(ref _recoveryVideo, path);
                            }
                            Interlocked.Exchange(ref _forceKeyFrame, 1);
                            long? activeSince = null;
                            long baselineSequence = 0;
                            while (ReferenceEquals(Volatile.Read(ref _recoveryVideo), path))
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(200), _session.Token);
                                if (relay && activeSince is null && round!.IsCancellationRequested)
                                    AbortRecoveredPath(path, "relay-first-frame-timeout");
                                if (stableAttempt == attempt || !ReferenceEquals(Volatile.Read(ref _activeRecovered), path))
                                    continue;
                                if (activeSince is null)
                                {
                                    round?.CancelAfter(Timeout.Infinite);
                                    activeSince = Environment.TickCount64;
                                    baselineSequence = Interlocked.Read(ref _lastVideoWritten);
                                }
                                // Keep ticket sequences monotonic. Only the retry delay resets.
                                if (Environment.TickCount64 - activeSince.Value >= 8000 &&
                                    Interlocked.Read(ref _lastVideoWritten) - baselineSequence >= 30 &&
                                    (!_recoverQuicControl || Volatile.Read(ref _lastConfirmedRecoveryControl) == attempt))
                                    stableAttempt = attempt;
                            }
                        }
                    }
                    catch (TimeoutException) { HostSessionLog.Write(relayProbe?.Report("timeout") ?? "udp_recovery_probe result=timeout"); }
                }
                catch (OperationCanceledException) when (!_session.IsCancellationRequested && attemptToken.IsCancellationRequested)
                {
                    if (relay) continue;
                    cancelledOffer = Volatile.Read(ref _currentProbe)?.Result.Task;
                    HostSessionLog.Write("ice_recovery_probe result=network-changed");
                }
                finally
                {
                    Interlocked.CompareExchange(ref _preparedRecoveryControl, 0, attempt);
                    if (cancelledOffer is null && current is not null)
                        Interlocked.CompareExchange(ref _currentProbe, null, current);
                    if (relay)
                    {
                        if (relayRate > 0)
                        {
                            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                            try { await RelayProxyProtocol.Release(_relayProxy!, attempt, release.Token); }
                            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
                            { _relayRecovery = false; _relayProxy!.Dispose(); }
                        }
                        relayFailures = stableAttempt == attempt ? 0 : relayFailures + 1;
                        nextRelay = Environment.TickCount64 + (long)QuicRecoveryProtocol.RelayInterval(relayFailures, Random.Shared.NextDouble()).TotalMilliseconds;
                    }
                }
            }
        }

        private WindowsQuicDatagrams? OpenRelayListener()
        {
            try { return identity.ListenRelay(); }
            catch (Exception error) when (QuicDatagramAttachment.Recoverable(error))
            {
                _relayRecovery = false;
                HostSessionLog.Write($"relay_quic result=unavailable type={error.GetType().Name}");
                return null;
            }
        }

        private async Task<bool> CompleteIceNominationAsync(LibjuiceIceVideoPath recoveryIce, RecoveryProbe current, CancellationToken attemptToken)
        {
            using var nomination = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
            nomination.CancelAfter((_relayRecovery ? QuicRecoveryProtocol.RelayIceLimit : QuicRecoveryProtocol.IceNominationLimit) + TimeSpan.FromSeconds(2));
            try
            {
                string? remote = await current.IceDescription.Task.WaitAsync(nomination.Token);
                if (remote is null) return false;
                var nominated = recoveryIce.Nominate(remote, nomination.Token);
                if (await Task.WhenAny(nominated, current.Result.Task) == current.Result.Task &&
                    (await current.Result.Task).Width == 0)
                {
                    await nomination.CancelAsync();
                    try { await nominated; }
                    catch (OperationCanceledException) when (!_session!.IsCancellationRequested) { }
                    attemptToken.ThrowIfCancellationRequested();
                    return false;
                }
                if (!await nominated)
                {
                    HostSessionLog.Write("ice_nomination result=failed");
                    return false;
                }
                HostSessionLog.Write($"ice_selected attempt={current.Attempt} " +
                    (recoveryIce.SelectedRemote?.Diagnostic ?? "remote_family=unknown remote_type=unknown"));
                return true;
            }
            catch (OperationCanceledException) when (!attemptToken.IsCancellationRequested)
            {
                HostSessionLog.Write("ice_recovery_nomination result=timeout");
                return false;
            }
        }

        private async Task WatchProducerAsync()
        {
            Task diagnostic = Task.CompletedTask;
            long nextSample = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(_session!.Token))
            {
                var action = _producerWatch.Poll(Environment.TickCount64);
                if (action == ProducerAction.None) continue;
                Interlocked.Exchange(ref _forceKeyFrame, 1);
                long revision = _producerWatch.Revision;
                string blockedStage = _producerWatch.Stage;
                if (diagnostic.IsCompleted && Environment.TickCount64 >= nextSample)
                {
                    nextSample = Environment.TickCount64 + 10000;
                    var token = _session.Token;
                    diagnostic = Task.Run(async () =>
                    {
                        try
                        {
                            if (!DiagnosticLogSetting.Host.Enabled || token.IsCancellationRequested) return;
                            var trace = await ProducerStackProbe.Capture(_producerWatch.ProducerId, token);
                            HostSessionLog.WriteSampleAlways($"producer_stack stage={blockedStage} same_operation={revision == _producerWatch.Revision} {trace}");
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            if (!token.IsCancellationRequested)
                                HostSessionLog.WriteSampleAlways($"producer_stack result=failed error={ex.GetType().Name}");
                        }
                    });
                }
                HostSessionLog.Write($"producer_watch action={action} stage={_producerWatch.Stage} encoded={Interlocked.Read(ref _lastEncoded)} sent={Interlocked.Read(ref _lastVideoWritten)} queue_depth={_queue.Depth}");
            }
        }

        private async Task WatchNetworkQualityAsync()
        {
            if (_adaptation is null && !_recoverVideo) { await Task.Delay(Timeout.Infinite, _session!.Token); return; }
            var watch = new QuicReturnPathWatch();
            WindowsQuicDatagrams? previous = null;
            long nextQuality = Environment.TickCount64 + 1000;
            long previousWritten = 0, unchangedSince = 0;
            int lastAppliedSendLimit = QuicBitrateController.InitialSendLimit;
            bool quietReported = false;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_standbyVideo is null ? 1000 : 100));
            while (await timer.WaitForNextTickAsync(_session!.Token))
            {
                var recovered = Volatile.Read(ref _activeRecovered);
                var source = recovered?.Datagrams ?? (Volatile.Read(ref _fallbackRequested) == 0 ? _datagrams : null);
                long now = Environment.TickCount64;
                if (!ReferenceEquals(previous, source))
                {
                    previous = source;
                    watch = new QuicReturnPathWatch(recovered is null ? null : now);
                    lastAppliedSendLimit = QuicBitrateController.InitialSendLimit;
                }
                var snapshot = source?.ReadPathStatistics();
                if (_standbyVideo is not null && source is not null &&
                    watch.Observe(now, Interlocked.Read(ref _lastVideoWritten), snapshot))
                {
                    if (recovered is null) RequestTcpFallback("udp-host-send-interrupted");
                    else if (ReferenceEquals(recovered, Volatile.Read(ref _activeRecovered)))
                        AbortRecoveredPath(recovered, "udp-host-send-interrupted");
                    HostSessionLog.Write($"udp_return_silent rx={snapshot?.ReceivedPackets} tx={snapshot?.Send?.SentPackets} rtt_us={snapshot?.RttMicroseconds}");
                    continue;
                }
                if (watch.PrepareKeyFrame && source is not null && _standbyVideo is not null)
                    Interlocked.Exchange(ref _forceKeyFrame, 1);
                if (now < nextQuality) continue;
                nextQuality = now + 1000;
                long waitMs = (long)Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _captureBackpressureTicks)).TotalMilliseconds;
                long written = Interlocked.Read(ref _lastVideoWritten);
                // Continue observing the same producer on standby TCP. Only
                // the datagram counters below need a live QUIC path.
                long queueWaitMs = (long)Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _queueBackpressureTicks)).TotalMilliseconds;
                (recovered?.Adaptation ?? _adaptation)?.ObserveProducerWait(now, queueWaitMs, written);
                // A static desktop is legal. Emit one progress snapshot, not an error or reconnect.
                if (written != previousWritten)
                {
                    previousWritten = written;
                    unchangedSince = now;
                    quietReported = false;
                }
                else if (written != 0 && !quietReported && now - unchangedSince >= 1500)
                {
                    quietReported = true;
                    HostSessionLog.Write($"video_quiet stage={_producerWatch.Stage} captures={Interlocked.Read(ref _lastCaptured)} encoded={Interlocked.Read(ref _lastEncoded)} sent={written} queue_depth={_queue.Depth} producer_wait_ms={waitMs} recovered={recovered is not null}");
                }
                if (DiagnosticLogSetting.Host.Detailed)
                    HostSessionLog.WriteSample($"video_progress session_id={_diagnosticSessionId} recovered={recovered is not null} captures={Interlocked.Read(ref _lastCaptured)} encoded={Interlocked.Read(ref _lastEncoded)} sent={written} send_ms={Interlocked.Read(ref _lastSendMs)} queue_depth={_queue.Depth} producer_wait_ms={waitMs} queue_wait_ms={queueWaitMs}");
                if (recovered is not null)
                {
                    if (snapshot is { Send: not null } recoveredSample)
                    {
                        recovered.Adaptation.Observe(recoveredSample);
                        int limit = recovered.Adaptation.RecommendedVideoSendLimit(
                            _video?.Current.Bitrate ?? VideoSettingsProtocol.Default.Bitrate, recoveredSample.RttMicroseconds);
                        if (limit != lastAppliedSendLimit)
                        {
                            try { recovered.Datagrams.SetVideoSendLimit(limit); lastAppliedSendLimit = limit; }
                            catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException) { }
                        }
                        if (recovered.Adaptation.PreferReliableMedia && ReferenceEquals(recovered, Volatile.Read(ref _activeRecovered)))
                        {
                            AbortRecoveredPath(recovered, "udp-recovered-persistent-loss");
                        }
                    }
                }
                else if (_adaptation is not null && (Volatile.Read(ref _fallbackRequested) == 0 || Volatile.Read(ref _activeAudio) is { UsesDatagrams: true }) &&
                    (snapshot ?? _datagrams!.ReadPathStatistics()) is { Send: not null } sample)
                {
                    _adaptation.Observe(sample);
                    if (Volatile.Read(ref _fallbackRequested) == 0 && _datagrams is not null)
                    {
                        int limit = _adaptation.RecommendedVideoSendLimit(
                            _video?.Current.Bitrate ?? VideoSettingsProtocol.Default.Bitrate, sample.RttMicroseconds);
                        if (limit != lastAppliedSendLimit)
                        {
                            try { _datagrams.SetVideoSendLimit(limit); lastAppliedSendLimit = limit; }
                            catch (Exception error) when (QuicDatagramAttachment.Recoverable(error) || error is ObjectDisposedException) { }
                        }
                    }
                    if (Volatile.Read(ref _activeAudio) is { UsesDatagrams: true } audio)
                    {
                        if (_opusFormat == SystemAudioFormat.AutomaticOffer) audio.SetOpusBitrate(_adaptation.AudioBitrate);
                        audio.SetOpusLossPercent(_adaptation.AudioLossPercent);
                    }
                    if (_standbyVideo is not null && _adaptation.PreferReliableMedia)
                        RequestTcpFallback("udp-persistent-loss");
                }
            }
            await Task.Delay(Timeout.Infinite, _session.Token);
        }

        private async Task WatchTcpFallbackAsync()
        {
            while (_standbyVideo is not null)
            {
                Packet request;
                try { request = await Wire.Read(_standbyMedia!, _session!.Token, 2048); }
                catch (Exception error) when (!_relayRecovery && (_directTcpStandby || _quicBudget != 0 || Volatile.Read(ref _activeRecovered) is not null) &&
                    !_session!.IsCancellationRequested && error is IOException or SocketException)
                {
                    // An active video path can outlive its optional standby.
                    break;
                }
                if (_offerStandbyKeepAlive && request == new Packet(TcpVideoFallbackProtocol.KeepAlive))
                    continue;
                if (!QuicRecoveryProtocol.IsFallback(request))
                    throw new InvalidDataException("Invalid TCP media fallback request");
                HandleFallback(request.Sequence);
            }
            await Task.Delay(Timeout.Infinite, _session!.Token);
        }

        private WindowsSessionSnapshot TestDesktop() =>
            new(1, 0, true, "Default", Volatile.Read(ref _transitionPhase) == 1 ? null : "Default");

        private async Task SimulateLocalElevationAsync()
        {
            if (_simulatedPause)
            {
                await _firstFrameSent.Task.WaitAsync(_session!.Token);
                await _desktopPause.Begin(TestDesktop()).WaitAsync(_session.Token);
                Volatile.Write(ref _transitionPhase, 1);
                await WriteControlAsync(new("desktop-paused-v2"));
                if (_pauseClock is not null)
                {
                    _pauseClock.Expire();
                    await Task.Delay(Timeout.Infinite, _session.Token);
                    return;
                }
                await Task.Delay(1100, _session.Token);
                Volatile.Write(ref _transitionPhase, 2);
                await WriteControlAsync(new("desktop-resumed-v2"));
                _desktopPause.Resume(TestDesktop());
            }
            await Task.Delay(Timeout.Infinite, _session!.Token);
        }

        private async Task RunPointerSenderAsync()
        {
            try
            {
                var reader = new PointerObservationReader();
                while (true)
                {
                    var item = await _pointerQueue!.Read(_session!.Token);
                    var update = await reader.Read(item, _session.Token);
                    if (update is null) continue;
                    var packet = PointerProtocol.Encode(update, _displayVersion != 0);
                    await WriteControlAsync(packet);
                    if (DiagnosticLogSetting.Host.Detailed)
                        HostSessionLog.WriteSample($"cursor_stage=send session_id={_diagnosticSessionId} source={item.Source} queue_dropped={_pointerQueue.Dropped} {CursorDiagnostics.Describe(packet.Pointer!)}");
                }
            }
            catch (ChannelClosedException) when (_session!.IsCancellationRequested) { }
        }

        private async Task RunEncoderStatusSenderAsync()
        {
            try
            {
                while (!_session!.IsCancellationRequested)
                    await WriteControlAsync(await _encoderStatusQueue!.Read(_session.Token));
            }
            catch (ChannelClosedException) when (_session!.IsCancellationRequested) { }
        }

        private static void LogDatagramFailure(Exception error, long attempt, long sequence, long start, int bytes)
        {
            string cause = error switch
            {
                DatagramFrameSizeException => "size",
                QuicVideoQueueTimeoutException timeout => $"credit_timeout blocked_ms={timeout.BlockedMilliseconds} rtt_us={timeout.RttMicroseconds}",
                OperationCanceledException => "deadline_or_path_cancelled",
                _ => error.GetType().Name
            };
            HostSessionLog.Write($"quic_send_failed attempt={attempt} frame={sequence} bytes={bytes} elapsed_ms={(long)Stopwatch.GetElapsedTime(start).TotalMilliseconds} cause={cause}");
        }

        private async Task RunMediaSenderAsync()
        {
            bool usingStandby = _quicBudget == 0 && _standbyVideo is not null && !_directTcpStandby;
            bool usingRecoveredUdp = false;
            long? resumedSequence = null;
            bool oversized = backend == "test-oversized-udp";
            Task<QueuedFrame>? pending = null;
            QueuedFrame? rgbReference = null;
            int rgbDeltaCount = 0;
            long lastChromaSequence = 0;
            long sentPauseRevision = 0;
            var metrics = new PipelineMetrics();
            long pacingStart = Stopwatch.GetTimestamp();
            bool blurLab = BlurLabScene(backend) is not null;
            int nextLabHold = blurLab && Environment.GetEnvironmentVariable("RD_VIDEO_KEY_HOLD") == "1" ? 18000 : 0;
            bool paceInitial = !blurLab || Environment.GetEnvironmentVariable("RD_VIDEO_LEGACY_QUEUE") != "1";
            bool holdRecovery = blurLab && Environment.GetEnvironmentVariable("RD_VIDEO_RECOVERY_HOLD") == "1";
            bool holdPrediction = blurLab && Environment.GetEnvironmentVariable("RD_VIDEO_PREDICTION_HOLD") == "1";
            var blurTraffic = DiagnosticLogSetting.Host.Detailed ? new VideoSendWindow(HostSessionLog.WriteSample) : null;
            double last = 0;
            long stale = 0;
            CancellationTokenSource? deadlineCts = null;
            CancellationToken deadlineParent = default;
            try
            {
                while (true)
                {
                    pending ??= _queue.Read(_session!.Token).AsTask();
                    var heartbeatPath = Volatile.Read(ref _recoveryVideo);
                    var udp = usingRecoveredUdp && heartbeatPath is { Aborted: false } ? heartbeatPath.Video :
                        !usingStandby && Volatile.Read(ref _fallbackRequested) == 0 ? _videoChannel as DatagramVideoChannel : null;
                    if (udp is not null && !pending.IsCompleted)
                    {
                        try { await pending.WaitAsync(DatagramVideoChannel.HeartbeatInterval, _session!.Token); }
                        catch (TimeoutException)
                        {
                            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
                            heartbeat.CancelAfter(DatagramVideoChannel.HeartbeatInterval);
                            long heartbeatStart = Stopwatch.GetTimestamp();
                            try { await udp.SendHeartbeat(heartbeat.Token); }
                            catch (Exception error) when (_standbyVideo is not null && !_session.IsCancellationRequested &&
                                QuicDatagramAttachment.Recoverable(error))
                            {
                                LogDatagramFailure(error, heartbeatPath?.Sequence ?? 0, 0, heartbeatStart, 0);
                                if (usingRecoveredUdp) AbortRecoveredPath(heartbeatPath, "udp-host-send-interrupted");
                                else RequestTcpFallback("udp-host-send-interrupted");
                            }
                            continue;
                        }
                    }
                    var queued = await pending;
                    using var completion = new VideoWriteBarrier.Completion(queued.Barrier, queued.Frame.Sequence);
                    pending = null;
                    double queueWait = Stopwatch.GetElapsedTime(queued.EnqueuedAt).TotalMilliseconds;
                    if (!oversized && queueWait > 250)
                    {
                        stale++;
                        if (blurLab) Console.WriteLine($"lab_blur stale {queued.Frame.Sequence} {(long)(queueWait * 1000)}");
                        if (stale <= 12)
                            HostSessionLog.WriteSample($"video_skip reason=queue_age frame={queued.Frame.Sequence} display={queued.Frame.DisplayGeneration} video={queued.Frame.VideoGeneration} wait_ms={(long)queueWait}");
                        Interlocked.Exchange(ref _forceKeyFrame, 1);
                        continue;
                    }
                    long pauseRevision = Volatile.Read(ref _videoPauseRevision);
                    if (_desktopPause.IsPaused || pauseRevision < 0 || queued.PauseRevision != pauseRevision) continue;
                    var frame = queued.Frame;
                    if (sentPauseRevision != pauseRevision)
                    {
                        if (!frame.KeyFrame)
                        {
                            Interlocked.Exchange(ref _forceKeyFrame, 1);
                            continue;
                        }
                        rgbReference = null;
                        rgbDeltaCount = 0;
                        lastChromaSequence = 0;
                    }
                    if (elevated?.Desktop is not null && frame.DisplayGeneration != _displays!.Switch.Generation) continue;
                    if (_chromaShortGop && frame.Codec == MediaCodec.H264444 && !frame.KeyFrame &&
                        (lastChromaSequence == 0 || frame.Sequence != lastChromaSequence + 1))
                    {
                        Interlocked.Exchange(ref _forceKeyFrame, 1);
                        continue;
                    }

                    bool independentlyDecodable = MediaProtocol.CanStartPath(frame);
                    var candidate = Volatile.Read(ref _recoveryVideo);
                    if (candidate is { Aborted: true })
                    {
                        if (usingRecoveredUdp && !independentlyDecodable) { Interlocked.Exchange(ref _forceKeyFrame, 1); continue; }
                        if (usingRecoveredUdp) resumedSequence = candidate.Sequence;
                        usingRecoveredUdp = false;
                        Interlocked.CompareExchange(ref _activeRecovered, null, candidate);
                        Interlocked.CompareExchange(ref _recoveryVideo, null, candidate);
                    }
                    else if (usingStandby && candidate is { Aborted: false } && independentlyDecodable)
                        usingRecoveredUdp = true;
                    if (Volatile.Read(ref _fallbackRequested) != 0 && !usingStandby)
                    {
                        if (!independentlyDecodable)
                        {
                            Interlocked.Exchange(ref _forceKeyFrame, 1);
                            continue;
                        }
                        usingStandby = true;
                        RetireInitialVideoPath();
                    }
                    if (Volatile.Read(ref _replacement) is { } freshVideo && !ReferenceEquals(_videoChannel, freshVideo))
                    {
                        if (!independentlyDecodable)
                        {
                            Interlocked.Exchange(ref _forceKeyFrame, 1);
                            continue;
                        }
                        rgbReference = null;
                        rgbDeltaCount = 0;
                        _videoChannel = freshVideo;
                    }

                    var output = usingRecoveredUdp ? candidate!.Video : usingStandby ? _standbyVideo! : _videoChannel;
                    bool losslessTcp = (frame.Codec is MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles) && output is TcpTlsVideoChannel;
                    bool delta = false;
                    if (queued.Rgb is { } current)
                    {
                        long encodeStarted = Stopwatch.GetTimestamp();
                        byte[]? deltaBytes = null;
                        // Consume refresh requests at the sender, where dropping an unsent capture cannot erase them.
                        if (losslessTcp && ReferenceEquals(output, _videoChannel) &&
                            Interlocked.Exchange(ref _forceIndependentRgb, 0) == 0 && rgbDeltaCount < 30 &&
                            rgbReference is { Rgb: { } previous } reference &&
                            reference.Frame.Width == frame.Width && reference.Frame.Height == frame.Height &&
                            reference.Frame.DisplayGeneration == frame.DisplayGeneration &&
                            reference.Frame.VideoGeneration == frame.VideoGeneration)
                        {
                            deltaBytes = LosslessRgbDelta.TryEncode(current, previous, frame.Width, frame.Height, reference.Frame.Sequence);
                        }
                        var encoded = DeflateBgra.EncodeBest(current, frame.Width, frame.Height, deltaBytes);
                        delta = encoded.Codec == MediaCodec.DeflateBgraDelta;
                        frame = frame with
                        {
                            Data = encoded.Data,
                            Codec = encoded.Codec,
                            KeyFrame = !delta,
                            EncodeMicroseconds = frame.EncodeMicroseconds + (long)Stopwatch.GetElapsedTime(encodeStarted).TotalMicroseconds
                        };
                    }

                    int frameBytes = MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length;
                    if (!losslessTcp)
                    {
                        var parent = _quicBudget != 0 && !usingStandby && !usingRecoveredUdp ? _initialUdpLifetime!.Token : _session!.Token;
                        if (deadlineCts is null || deadlineParent != parent ||
                            (deadlineCts.IsCancellationRequested && !deadlineCts.TryReset()))
                        {
                            deadlineCts?.Dispose();
                            deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(parent);
                            deadlineParent = parent;
                        }
                        bool firstFrame = !_firstFrameSent.Task.IsCompleted;
                        var writeLimit = queued.Barrier is not null && frame.KeyFrame && output is DatagramVideoChannel
                            ? DatagramVideoChannel.KeyWriteLimit(frameBytes, _standbyVideo is not null, firstFrame || sentPauseRevision < 0)
                            : RelayVideoBudget.WriteLimit(frameBytes, output is TcpTlsVideoChannel && frame.KeyFrame, firstFrame);
                        deadlineCts.CancelAfter(writeLimit);
                    }
                    var sendPacer = frame.Codec == MediaCodec.H264444 && output is TcpTlsVideoChannel ? _chromaPacer : null;
                    long sendStart = Stopwatch.GetTimestamp();
                    sendPacer?.BeginSend(frameBytes);
                    try
                    {
                        // Synthetic-only: two repeatable sender stalls, after startup.
                        if (nextLabHold != 0 && frame.KeyFrame && frame.Data.Length >= 256 * 1024 &&
                            Stopwatch.GetElapsedTime(pacingStart).TotalMilliseconds >= nextLabHold)
                        {
                            nextLabHold = nextLabHold == 18000 ? 27000 : 0;
                            Console.WriteLine($"lab_blur hold {frame.Sequence} 280");
                            await Task.Delay(280, _session!.Token);
                        }
                        if (holdRecovery && usingRecoveredUdp && frame.KeyFrame && Volatile.Read(ref _activeRecovered) is null)
                        {
                            holdRecovery = false;
                            Console.WriteLine($"lab_blur hold {frame.Sequence} 280");
                            await Task.Delay(280, deadlineCts!.Token);
                        }
                        if (holdPrediction && !frame.KeyFrame && Stopwatch.GetElapsedTime(pacingStart).TotalSeconds >= 22)
                        {
                            holdPrediction = false;
                            Console.WriteLine($"lab_blur prediction_hold {frame.Sequence} 2100");
                            await Task.Delay(2100, deadlineCts!.Token);
                        }
                        if (backend == "test-h264-444-backpressure")
                            await Task.Delay(100, _session!.Token);
                        if (pauseRevision != Volatile.Read(ref _videoPauseRevision)) continue;
                        if (paceInitial && !_firstFrameSent.Task.IsCompleted && usingStandby && !usingRecoveredUdp &&
                            _quicBudget > 0 && !_directTcpStandby && !_lockedConsole && _displayVersion > 0 &&
                            frame is { Codec: MediaCodec.H264, KeyFrame: true, DisplayGeneration: > 0 } &&
                            frame.Data.Length >= 64 * 1024 && ReferenceEquals(output, _standbyVideo))
                            Volatile.Write(ref _initialStandby, new(frame.DisplayGeneration, Environment.TickCount64));
                        if (losslessTcp)
                        {
                            await _bandwidth.Send(SendPriority.Media, frameBytes,
                                () => ((TcpTlsVideoChannel)output).WriteLossless(frame, TimeSpan.FromSeconds(2),
                                    TimeSpan.FromSeconds(20), _session!.Token), _session!.Token);
                            rgbReference = queued.Rgb is not null && ReferenceEquals(output, _videoChannel) ? queued : null;
                            rgbDeltaCount = delta ? rgbDeltaCount + 1 : 0;
                            long losslessElapsedMs = (long)Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds;
                            if (delta || losslessElapsedMs >= 250)
                                HostSessionLog.WriteSample($"rgb_video_send sequence={frame.Sequence} bytes={frame.Data.Length} elapsed_ms={losslessElapsedMs} codec={frame.Codec}");
                        }
                        else
                            await _bandwidth.Send(SendPriority.Media, frameBytes, () => output.Write(frame, deadlineCts!.Token), deadlineCts!.Token);
                        if (_chromaShortGop) lastChromaSequence = frame.Codec == MediaCodec.H264444 ? frame.Sequence : 0;
                        sendPacer?.RecordSend(frameBytes, Stopwatch.GetTimestamp() - sendStart);
                        if (usingRecoveredUdp)
                        {
                            lock (_pathLock)
                                if (candidate is { Aborted: false } && ReferenceEquals(_recoveryVideo, candidate))
                                    Volatile.Write(ref _activeRecovered, candidate);
                        }
                    }
                    catch (OperationCanceledException) when (output is DatagramVideoChannel && _standbyVideo is null &&
                        deadlineCts?.IsCancellationRequested == true && !_session!.IsCancellationRequested &&
                        !deadlineParent.IsCancellationRequested)
                    {
                        if (blurLab)
                            Console.WriteLine($"lab_blur deadline {frame.Sequence} {frameBytes} {(long)Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds}");
                        if (queued.Barrier is null || !VideoWriteBarrier.CanRestart(_standbyVideo is not null,
                            !_firstFrameSent.Task.IsCompleted, sentPauseRevision)) throw;
                        // The receiver can abandon incomplete datagram assemblies.
                        // Reuse the resume guard to reject predictions until a fresh
                        // key succeeds. A second deadline ends the session as before.
                        sentPauseRevision = -1;
                        Interlocked.Exchange(ref _forceKeyFrame, 1);
                        HostSessionLog.WriteSample($"video_skip reason=datagram_deadline frame={frame.Sequence} bytes={frameBytes}");
                        continue;
                    }
                    catch (TimeoutException error) when (losslessTcp && !_session!.IsCancellationRequested)
                    {
                        HostSessionLog.Write($"rgb_video_send_timeout sequence={frame.Sequence} bytes={frame.Data.Length} elapsed_ms={(long)Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds} reason={error.Message}");
                        throw;
                    }
                    catch (Exception error) when (usingRecoveredUdp && !_session!.IsCancellationRequested && QuicDatagramAttachment.Recoverable(error))
                    {
                        LogDatagramFailure(error, candidate!.Sequence, frame.Sequence, sendStart, frameBytes);
                        if (error is QuicVideoQueueTimeoutException) candidate.Adaptation.OnCreditTimeout();
                        AbortRecoveredPath(candidate, error is DatagramFrameSizeException ? "udp-frame-too-large" : "udp-host-send-interrupted");
                        continue;
                    }
                    catch (Exception error) when (!usingStandby && _standbyVideo is not null && !_session!.IsCancellationRequested &&
                        QuicDatagramAttachment.Recoverable(error))
                    {
                        if (!_directTcpStandby) LogDatagramFailure(error, 0, frame.Sequence, sendStart, frameBytes);
                        if (error is QuicVideoQueueTimeoutException) _adaptation?.OnCreditTimeout();
                        RequestTcpFallback(_directTcpStandby ? TcpVideoFallbackProtocol.Reason :
                            error is DatagramFrameSizeException ? "udp-frame-too-large" : "udp-host-send-interrupted");
                        if (error is not DatagramFrameSizeException || !independentlyDecodable)
                            continue;
                        // The length check runs before any UDP fragment is sent.
                        usingStandby = true;
                        if (frame.Codec is MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles && _standbyVideo is TcpTlsVideoChannel standbyTcp)
                            await standbyTcp.WriteLossless(frame, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), _session.Token);
                        else
                        {
                            using var tcpDeadline = CancellationTokenSource.CreateLinkedTokenSource(_session.Token);
                            tcpDeadline.CancelAfter(RelayVideoBudget.WriteLimit(frameBytes, frame.KeyFrame));
                            await _standbyVideo.Write(frame, tcpDeadline.Token);
                        }
                        RetireInitialVideoPath();
                    }
                    finally
                    {
                        if (!losslessTcp && deadlineCts is { IsCancellationRequested: false })
                            deadlineCts.CancelAfter(Timeout.Infinite);
                        sendPacer?.EndSend();
                    }

                    var sendElapsed = Stopwatch.GetElapsedTime(sendStart);
                    Interlocked.Exchange(ref _lastSendMs, (long)sendElapsed.TotalMilliseconds);
                    Interlocked.Exchange(ref _lastVideoWritten, frame.Sequence);
                    sentPauseRevision = pauseRevision;
                    if (blurLab || blurTraffic is not null)
                    {
                        var path = usingStandby && !usingRecoveredUdp ? _standbyVideo! : output;
                        long sentBytes = path is DatagramVideoChannel datagrams ? datagrams.LastWriteBytes : frameBytes;
                        if (blurLab)
                            Console.WriteLine($"lab_blur sent {frame.Sequence} {sentBytes} {(long)(queueWait * 1000)} {(long)sendElapsed.TotalMicroseconds} {path.TransportName} {queued.RefinementKey}");
                        blurTraffic?.Sent((long)Stopwatch.GetElapsedTime(pacingStart).TotalMilliseconds, frame.Sequence,
                            path.TransportName, usingRecoveredUdp, frame.KeyFrame, frame.Data.Length, sentBytes,
                            queueWait, sendElapsed.TotalMilliseconds, queued.RefinementKey);
                    }
                    metrics.Add("queue_wait", queueWait);
                    metrics.Add("send", sendElapsed.TotalMilliseconds);
                    metrics.Add("capture", frame.CaptureMicroseconds / 1000d);
                    metrics.Add("encode", frame.EncodeMicroseconds / 1000d);
                    double now = Stopwatch.GetElapsedTime(pacingStart).TotalMilliseconds;
                    if (last > 0) metrics.Add("frame_interval", now - last);
                    last = now;
                    Interlocked.Add(ref _mediaSentBytes, frameBytes);
                    metrics.Frame(frameBytes);
                    if (_firstFrameSent.TrySetResult() && expectedDisplayIdentity is not null &&
                        shellSessionId is { } virtualDisplaySession)
                        ShellBridge.Emit("virtual-display-frame-sent", sessionId: virtualDisplaySession);
                    if (usingStandby && !usingRecoveredUdp)
                    {
                        _firstStandbyFrameSent.TrySetResult();
                        if (resumedSequence is { } sequence)
                        {
                            HostSessionLog.Write($"media_fallback phase=standby_sent sequence={sequence} frame={frame.Sequence}");
                            resumedSequence = null;
                        }
                    }
                }
            }
            finally
            {
                blurTraffic?.Finish((long)Stopwatch.GetElapsedTime(pacingStart).TotalMilliseconds);
                deadlineCts?.Dispose();
                Console.WriteLine("media " + metrics.Report(_queue.Dropped + stale, _queue.Depth));
            }
        }

        private bool ExternalRdpOwnsSession(WindowsSessionSnapshot snapshot) =>
            _loopbackSession is { } sessionId && snapshot.SessionId == sessionId &&
            snapshot.SessionChangeFrom(_originalDesktop!) is null && snapshot.ConnectionState == 0 &&
            WindowsSessionTable.ReadRdpPeer(sessionId) is { } peer && !WindowsSessionTable.IsLoopbackPeer(peer);

        private Task BuildSessionWatch()
        {
            var sessionClock = Stopwatch.StartNew();
            WindowsSessionSnapshot TransitionSnapshot()
            {
                var initial = new WindowsSessionSnapshot(1, 0, true, "Default", "Default", Locked: false, ConsoleSessionId: 1);
                if (sessionClock.Elapsed < TimeSpan.FromSeconds(2)) return initial;
                return backend switch
                {
                    "test-session-locked" => initial with { Locked = true },
                    "test-session-switched" => initial with { ConsoleSessionId = 2 },
                    "test-session-desktop" => initial with { InputDesktop = null, InputDesktopOpenError = 5 },
                    _ => initial with { ConnectionState = 4 }
                };
            }
            _loopbackSession = _originalDesktop is { SessionId: { } initialSession } &&
                initialSession != _originalDesktop.ConsoleSessionId &&
                WindowsSessionTable.ReadRdpPeer(initialSession) is { } initialPeer && WindowsSessionTable.IsLoopbackPeer(initialPeer)
                    ? initialSession : null;
            WindowsSessionSnapshot ReadWithClientCheck()
            {
                var snapshot = WindowsSessionAccess.Read();
                if (ExternalRdpOwnsSession(snapshot))
                    throw new WindowsSessionUnavailableException("session-taken-over");
                return snapshot;
            }
            return backend is "test-session-unavailable" or "test-session-locked" or "test-session-switched" or "test-session-desktop"
                ? WindowsSessionAccess.Watch(_session!.Token, TransitionSnapshot)
                : _simulatedPause ? WindowsSessionAccess.Watch(_session!.Token, TestDesktop, authorize: _desktopPause.Check)
                : _synthetic ? Task.Delay(Timeout.Infinite, _session!.Token)
                : WindowsSessionAccess.Watch(_session!.Token, ReadWithClientCheck, authorize:
                    elevated?.Desktop is null ? _desktopPause.CheckOrAutoPause : CheckServiceDesktop);
        }

        private async Task WatchAdminAsync()
        {
            if (elevated is null) { await Task.Delay(Timeout.Infinite, _session!.Token); return; }
            await elevated.Completion.WaitAsync(_session!.Token);
            throw new IOException("Administrator input worker disconnected");
        }

        private async Task ShutdownAsync(
            SessionWorkers workers,
            string workerName,
            Task first,
            Task fixtureDisplayRouting,
            Task fileWorker,
            Task audioWorker,
            Task fixtureMicrophoneRouting)
        {
            var deadlineEnd = sessionDeadline?.EndReason;
            if (lease is not null) admission!.MarkStopping(lease);
            string worker = _failures.First?.Worker ?? workerName;
            var failure = _failures.First;
            bool inputWorkerFailed = failure?.Worker == "admin-input";
            string? desktopEnd = (failure?.Error as WindowsSessionUnavailableException)?.Reason;
            if (inputWorkerFailed && desktopEnd is null && _originalDesktop is not null)
            {
                // The worker checks the same Windows session and can disconnect before the Host watcher ticks.
                var currentDesktop = WindowsSessionAccess.Read();
                desktopEnd = currentDesktop.SessionChangeFrom(_originalDesktop) ?? currentDesktop.Denial;
            }
            if (desktopEnd == "session-not-active" && _originalDesktop is not null)
            {
                var currentDesktop = WindowsSessionAccess.Read();
                if (currentDesktop.ConnectionState == 4 && currentDesktop.SessionChangeFrom(_originalDesktop) is null)
                    desktopEnd = "session-disconnected";
            }
            if (shellSession?.ExternalRdpTakeover == true ||
                _loopbackSession is not null && ExternalRdpOwnsSession(WindowsSessionAccess.Read()))
                desktopEnd = "session-taken-over";

            HostSessionLog.Write($"session_end worker={worker} stage={failure?.Stage ?? "shutdown"} completed_frames={failure?.CompletedFrames ?? 0} state={first.Status} error_type={failure?.Error.GetType().Name ?? "none"} hresult=0x{failure?.Error.HResult ?? 0:X8} reason={failure?.Error.Message ?? "worker completed/cancelled"}");
            // Stop file I/O before closing the shared grants so transport loss can
            // suspend a resumable transfer instead of looking like a file denial.
            _fileSession!.Cancel();
            _gate.Revoke();

            if (_loopbackSession is not null &&
                (desktopEnd is "session-not-active" or "session-disconnected" ||
                 desktopEnd is null && shellSession?.WindowsDisconnected == true))
            {
                // WTS can report the loopback disconnect before the replacement client appears.
                _session!.Cancel();
                var transition = Stopwatch.StartNew();
                do
                {
                    if (shellSession?.ExternalRdpTakeover == true || ExternalRdpOwnsSession(WindowsSessionAccess.Read()))
                    {
                        desktopEnd = "session-taken-over";
                        break;
                    }
                    await Task.Delay(100);
                } while (transition.Elapsed < TimeSpan.FromMilliseconds(1500));
            }

            Exception? inputReleaseError = null;
            if (elevated is not null)
            {
                try { await elevated.End(CancellationToken.None); }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
                {
                    inputReleaseError = error;
                    HostSessionLog.Write($"admin_input_release_unconfirmed error_type={error.GetType().Name}");
                }
                finally { await elevated.DisposeAsync(); }
            }
            if (inputWorkerFailed && desktopEnd is null && shellSessionId is not null)
                ShellBridge.Emit("admin-worker-lost", sessionId: shellSessionId);

            if (stop.IsCancellationRequested || desktopEnd is not null || inputWorkerFailed)
            {
                // Bounded terminal notice distinguishes local stop from network loss.
                using var terminal = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try
                {
                    await _controlWrite!.WaitAsync(terminal.Token);
                    try
                    {
                        var reason = lease?.Replacement.IsCancellationRequested == true ? SessionEndReason.ReplacedByViewer :
                            shellSession?.WindowsDisconnected == true && desktopEnd is (null or "session-not-active" or "session-disconnected" or "session-locked")
                                ? SessionEndReason.WindowsSessionDisconnected : desktopEnd switch
                        {
                            "session-locked" => SessionEndReason.WindowsLocked,
                            "session-disconnected" => SessionEndReason.WindowsSessionDisconnected,
                            "session-taken-over" => SessionEndReason.ExternalRdpTookOver,
                            "physical-console-session-changed" => SessionEndReason.WindowsSessionChanged,
                            "input-desktop-unavailable" or "input-desktop-unsupported" or "thread-desktop-unsupported" or
                                "expected-desktop-transition-expired" => SessionEndReason.WindowsDesktopUnavailable,
                            null => inputWorkerFailed ? SessionEndReason.InputWorkerUnavailable : deadlineEnd,
                            _ => SessionEndReason.WindowsSessionUnavailable
                        };
                        var endPacket = new Packet("session-ended-v2", Text: "host-ended", EndReason: reason);
                        bool sentOnStandby = false;
                        if (reason == SessionEndReason.ReplacedByViewer && _controlFallback is not null)
                        {
                            using var handoff = CancellationTokenSource.CreateLinkedTokenSource(terminal.Token);
                            handoff.CancelAfter(TimeSpan.FromMilliseconds(500));
                            try { sentOnStandby = await _controlFallback.TryEndOnStandby(endPacket, handoff.Token); }
                            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
                            {
                                HostSessionLog.Write($"session_end_standby_failed error_type={error.GetType().Name}");
                            }
                        }
                        if (!sentOnStandby) await WriteControlPacketAsync(endPacket, terminal.Token);
                        if (reason == SessionEndReason.ReplacedByViewer)
                            HostSessionLog.Write($"viewer_session_ended reason={reason} standby={sentOnStandby}");
                        if (reason is SessionEndReason.ExternalRdpTookOver or SessionEndReason.MaximumDuration or SessionEndReason.InputIdleTimeout)
                            HostSessionLog.Write($"viewer_session_ended reason={reason}");
                    }
                    finally { _controlWrite.Release(); }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            }

            _session!.Cancel();
            _quicControl?.Dispose();
            controlSocket.Close();
            _mediaConnection?.Dispose();
            _dataConnection?.Dispose();
            _clipboardConnection?.Dispose();
            _audioConnection?.Dispose();
            _richClipboard?.Stop();
            _pointerQueue?.Complete();
            _encoderStatusQueue?.Complete();
            _queue.Complete();

            try
            {
                if (desktopEnd is not null && failure?.Error is not WindowsSessionUnavailableException)
                    throw new WindowsSessionUnavailableException(desktopEnd);
                if (failure is not null) ExceptionDispatchInfo.Capture(failure.Error).Throw();
                await first;
            }
            finally
            {
                await workers.Join();
                await Task.WhenAll(_displayWorkers.Values);
                await fixtureDisplayRouting;
                try { await fileWorker; }
                catch (Exception error) { HostSessionLog.Write($"file_worker_shutdown error_type={error.GetType().Name} hresult=0x{error.HResult:X8}"); }
                await audioWorker;
                try { await Task.WhenAll(_fixtureMicrophoneWorker, fixtureMicrophoneRouting); }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
                finally { _fixtureMicrophoneLifetime?.Dispose(); }
                HostSessionLog.Write($"channel_traffic control_rx={_controlTraffic.ReadBytes} control_tx={_controlTraffic.WrittenBytes} video_tx={Interlocked.Read(ref _mediaSentBytes)} file_rx={_dataTraffic?.ReadBytes ?? 0} file_tx={_dataTraffic?.WrittenBytes ?? 0} clipboard_rx={_clipboardTraffic?.ReadBytes ?? 0} clipboard_tx={_clipboardTraffic?.WrittenBytes ?? 0} audio_tx={_audioTraffic?.WrittenBytes ?? 0} microphone_rx={Interlocked.Read(ref _microphoneReceivedBytes)}");
                if (fileResumes is not null && (stop.IsCancellationRequested || inputWorkerFailed || failure?.Error is WindowsSessionUnavailableException))
                    await fileResumes.Clear();
                _gate.Revoke();
                try
                {
                    int heldBeforeRelease = _synthetic ? _inputDesktop?.HeldCount ?? 0 : 0;
                    _inputDesktop?.ReleaseAll();
                    if (_synthetic && heldBeforeRelease != 0)
                        HostSessionLog.Write($"test_input_cleanup before={heldBeforeRelease} after={_inputDesktop!.HeldCount}");
                }
                catch (IOException error)
                {
                    inputReleaseError ??= error;
                    HostSessionLog.Write($"input_cleanup_deferred error_type={error.GetType().Name}");
                }
                try
                {
                    var resources = GraphicsDiagnostics.Resources();
                    HostSessionLog.Write($"session_cleanup native_live_resources={(resources.Empty ? 0 : 1)} input_release_attempted=True");
                }
                catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
                {
                    HostSessionLog.Write($"session_cleanup native_live_resources=unavailable error_type={error.GetType().Name} input_release_attempted=True");
                }
                if (lease?.Replacement.IsCancellationRequested == true && inputReleaseError is not null)
                    throw new SessionInputCleanupException(inputReleaseError);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _inputDesktop?.Dispose();
            _initialUdpLifetime?.Dispose();
            _relayProxy?.Dispose();
            _replacementOwner?.Dispose();
            if (_richClipboard is not null) await _richClipboard.DisposeAsync();
            _clipboardLifetime?.Dispose();
            _fileSession?.Dispose();
            if (_clipboardPullClient is not null) await _clipboardPullClient.DisposeAsync();
            _audioLifetime?.Dispose();
            _controlWrite?.Dispose();
            _quicControl?.Dispose();
            _session?.Dispose();
            _audioConnection?.Dispose();
            _clipboardPullConnection?.Dispose();
            _clipboardConnection?.Dispose();
            _dataConnection?.Dispose();
            _relayVideoConnection?.Dispose();
            _mediaConnection?.Dispose();
            _attach?.Dispose();
            _audioSlot?.Dispose();
            _clipboardSlot?.Dispose();
            _dataSlot?.Dispose();
            _mediaSlot?.Dispose();
            _clipboardPullSlot?.Dispose();
            _iceVideo?.Dispose();
            _datagrams?.Dispose();
        }
    }
}
