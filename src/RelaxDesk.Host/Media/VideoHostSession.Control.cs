using System.Diagnostics;
using System.Globalization;
using System.Security.Authentication;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Host.Session;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    private sealed partial class SessionRunner
    {
        private async Task WriteControlPacketAsync(Packet packet, CancellationToken token)
        {
            var migration = _directControlReady is null ? null : await _directControlReady.Task.WaitAsync(token);
            await (_quicRecoveryControl?.Write(packet, token) ?? migration?.Write(packet, token) ??
                _controlFallback?.Write(packet, token) ?? Wire.Write(_controlTraffic, packet, token));
        }

        private async Task WriteControlAsync(Packet packet)
        {
            if (_directControlReady is not null) await _directControlReady.Task.WaitAsync(_session!.Token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            await _controlWrite!.WaitAsync(deadline.Token);
            try { await _bandwidth.Send(SendPriority.Control, 0, () => WriteControlPacketAsync(packet, deadline.Token), deadline.Token); }
            finally { _controlWrite.Release(); }
        }

        private void ReleaseDisplayInput()
        {
            if (elevated is not null) elevated.Release(_session!.Token).GetAwaiter().GetResult();
            else _inputDesktop?.ReleaseAll();
        }

        private Task ReleaseDisplayInputAsync()
        {
            if (elevated is not null) return elevated.Release(_session!.Token);
            _inputDesktop?.ReleaseAll();
            return Task.CompletedTask;
        }

        private void ReleaseControlInput()
        {
            int held = _synthetic ? _inputDesktop?.HeldCount ?? 0 : 0;
            ReleaseDisplayInput();
            if (_synthetic) HostSessionLog.Write($"test_control_handoff_release before={held} after={_inputDesktop?.HeldCount ?? 0}");
        }

        private async Task RunControlLoopAsync()
        {
            using var directControl = _prepareDirectControl ? await PrepareDirectControlAsync() : null;
            if (_prepareDirectControl && _stopAttachmentListener) listener.Stop();
            var lastInputSelection = _displays?.Active;
            var directControlMigration = directControl is null ? null : new DirectControlMigration(_controlTraffic,
                new TrafficAccountingStream(directControl.Stream, sharedCounters: _controlCounters), host: true, _session!.Token, ReleaseControlInput);
            _directControlReady?.TrySetResult(directControlMigration);
            if (directControlMigration is not null)
            {
                await _firstFrameSent.Task.WaitAsync(_session!.Token);
                await directControlMigration.OfferAfterFirstFrame(_session.Token);
            }
            while (true)
            {
                var packet = await (_quicRecoveryControl?.Read(_session!.Token) ?? directControlMigration?.Read(_session!.Token) ?? _controlFallback?.Read(_session!.Token) ??
                    SessionControl.Read(_controlTraffic, _session!.Token));
                if (await TryHandleSpecialControlPacketAsync(packet)) continue;

                if (_relayWindow is not null && packet.Kind == RelayVideoBudget.Progress)
                {
                    if (packet.Revision <= 0 || packet != new Packet(RelayVideoBudget.Progress, packet.Sequence, Revision: packet.Revision) ||
                        !_gate.AcceptControl(new Packet("ping-v2", packet.Sequence)))
                        throw new InvalidDataException("Invalid Relay receive report");
                    if (packet.Revision <= Interlocked.Read(ref _lastEncoded))
                        _relayWindow.Report(packet.Revision, Environment.TickCount64);
                    continue;
                }
                bool progressProbe = _canRebind && packet == new Packet("ping-v2", packet.Sequence,
                    Text: TcpVideoRebindProtocol.Capability, QueryVideoQueue: true);
                if (!_gate.AcceptControl(progressProbe ? packet with { Text = null } : packet))
                    throw new InvalidDataException("Unauthorized control event");

                switch (packet.Kind)
                {
                    case VideoSettingsProtocol.RequestKind:
                        _video!.Request(packet);
                        break;
                    case HostResolutionMenu.Request:
                    {
                        bool changed = _resolution != null && _displays!.TryChangeResolution(_resolution, packet,
                            () => _canForwardInput() && !_session!.IsCancellationRequested && !stop.IsCancellationRequested,
                            ReleaseDisplayInput);
                        HostSessionLog.Write($"host_resolution_change generation={packet.DisplayGeneration} width={packet.Width} height={packet.Height} applied={changed}");
                        if (!changed) await WriteControlAsync(new(HostResolutionMenu.Failed, DisplayGeneration: packet.DisplayGeneration));
                        break;
                    }
                    case "display-select-v2":
                    {
                        bool needRelease = false;
                        _displays!.Request(packet.DisplayId!, packet.DisplayGeneration, () => needRelease = true);
                        if (needRelease) await ReleaseDisplayInputAsync();
                        break;
                    }
                    case "display-configured-v2":
                        if (_displays!.Switch.ConfirmConfiguration(packet.DisplayGeneration) &&
                            elevated is not null && _displays.Active is { } active &&
                            active.Device == _elevatedDisplay && !ReferenceEquals(active, lastInputSelection))
                        {
                            // Rebind even when a mode change kept the same Windows device name.
                            await elevated.SelectDisplay(active.Device, _session!.Token);
                            lastInputSelection = active;
                            HostSessionLog.Write($"input_display_refresh_sent generation={packet.DisplayGeneration}");
                        }
                        break;
                    case "display-ready-v2":
                        if (_displays!.Switch.Confirm(packet.DisplayGeneration) && elevated?.Desktop is { } serviceDesktop &&
                            Volatile.Read(ref _desktopBinding) is { } binding && binding.DisplayGeneration == packet.DisplayGeneration &&
                            binding.Epoch == serviceDesktop.Epoch)
                            serviceDesktop.TryConfirmDisplayed(binding.Epoch);
                        break;
                    case "keyframe-v2":
                        await HandleKeyFrameRequestAsync(packet);
                        break;
                    case "ping-v2":
                        await HandlePingAsync(packet, progressProbe);
                        break;
                }
            }
        }

        private async Task<bool> TryHandleSpecialControlPacketAsync(Packet packet)
        {
            switch (packet.Kind)
            {
                case QuicRecoveryProtocol.ControlReadyKind:
                    if (!_recoverQuicControl || packet.Sequence <= 0 || packet.Sequence > Interlocked.Read(ref _lastRecoveryOffer) ||
                        packet != QuicRecoveryProtocol.ControlReady(packet.Sequence))
                        throw new InvalidDataException("Invalid QUIC control readiness");
                    if (Interlocked.CompareExchange(ref _preparedRecoveryControl, 0, packet.Sequence) == packet.Sequence &&
                        Volatile.Read(ref _recoveryVideo) is not null)
                    {
                        Volatile.Write(ref _lastConfirmedRecoveryControl, packet.Sequence);
                        await _quicRecoveryControl!.OfferAfterFirstFrame(_session!.Token);
                        HostSessionLog.Write($"quic_control_recovery result=offered attempt={packet.Sequence}");
                    }
                    return true;

                case QuicRecoveryProtocol.IceDescriptionKind:
                {
                    var pendingIce = Volatile.Read(ref _currentProbe);
                    if (!_iceRecovery || !QuicRecoveryProtocol.IsIceDescription(packet) ||
                        packet.Sequence > Interlocked.Read(ref _lastRecoveryOffer) ||
                        pendingIce?.Attempt == packet.Sequence &&
                        !pendingIce.IceDescription.TrySetResult(IceVideoProtocol.ValidateRemote(packet.Text, RelaxDesk.Core.Connection.AddressPreference.Parse(hello.AddressFamilyPreference))))
                        throw new InvalidDataException("Unexpected ICE recovery description");
                    return true;
                }

                case QuicRecoveryProtocol.ResultKind:
                {
                    if (packet.Code == 2 && packet.Sequence > 0 && packet == QuicRecoveryProtocol.RelayUnavailable(packet.Sequence)
                        && packet.Sequence <= Interlocked.Read(ref _lastRecoveryOffer))
                    {
                        if (Volatile.Read(ref _currentProbe) is { Relay: true } relay && relay.Attempt == packet.Sequence)
                        {
                            _relayRecovery = false;
                            relay.Result.TrySetResult(QuicRecoveryProtocol.Result(packet.Sequence, 0));
                        }
                        return true;
                    }
                    if (!QuicRecoveryProtocol.IsResult(packet, _recoverQuicControl))
                        throw new InvalidDataException("Invalid QUIC recovery result");
                    var probe = Volatile.Read(ref _currentProbe);
                    if (packet.Sequence > Interlocked.Read(ref _lastRecoveryOffer) ||
                        probe?.Attempt == packet.Sequence && !probe.Result.TrySetResult(packet))
                        throw new InvalidDataException("Unexpected QUIC recovery result");
                    return true;
                }

                case "input" or "input-v2":
                    await HandleInputPacketAsync(packet);
                    return true;

                case MicrophoneControl.QueryStatus when _microphoneUnavailable is not null:
                    if (!MicrophoneControl.IsStatusQuery(packet, _lastMicrophoneRequest))
                        throw new InvalidDataException("Invalid microphone status query");
                    _lastMicrophoneRequest = packet.Sequence;
                    await WriteControlAsync(new(MicrophoneControl.Status, packet.Sequence, Text: GetMicrophoneUnavailable()));
                    return true;

                case MicrophoneControl.Start or MicrophoneControl.Stop when hello.MicrophoneFormat == MicrophoneProtocol.Format:
                    await HandleMicrophoneControlAsync(packet);
                    return true;

                case DisplayVideoChannel.RequestKind:
                    await RequestIndependentDisplayAsync(packet);
                    return true;

                case VideoPauseProtocol.Request:
                    await HandleVideoPauseAsync(packet);
                    return true;

                case WallpaperThumbnailProtocol.RequestKind:
                    await HandleWallpaperThumbnailRequestAsync(packet);
                    return true;

                default:
                    return false;
            }
        }

        private async Task HandleInputPacketAsync(Packet packet)
        {
            if (_synthetic && _displays is null && elevated is null)
                throw new AuthenticationException("Input disabled in synthetic video test");
            Task<bool>? forwarding = null;
            bool needRelease = false;
            string? nextElevatedDisplay = null;
            string? mode = _supportsTextInjectionPolicy && packet.Input?.Kind == "text" ? packet.Input.TextMode : null;
            TextInjectionOutcome? outcome = new TextInjectionOutcome(TextInjectionRoute.Unavailable,
                "input_not_admitted", TextTargetCategory.Unknown);
            if (!_gate.TryExecuteInput(packet, () =>
                {
                    _session!.Token.ThrowIfCancellationRequested();
                    if (_desktopPause.IsPaused) return;
                    void Inject()
                    {
                        if (packet.DisplayId is { } targetId)
                        {
                            lock (_independentInputSync)
                            {
                                if (!_independentOnly || elevated is not null ||
                                    !_independentInputTargets.TryGetValue(targetId, out var target) ||
                                    target.Generation != packet.DisplayGeneration) return;
                                _inputTarget = target.Selection;
                                try
                                {
                                    bool injected = _inputDesktop!.TryInjectOrdinary(packet.Input!);
                                    if (mode != null) outcome = _inputDesktop.LastTextInjectionOutcome;
                                    if (injected)
                                    {
                                        _recordInputActivity?.Invoke();
                                        if (_synthetic) HostSessionLog.Write($"test_independent_display_input display={targetId}");
                                    }
                                }
                                finally { _inputTarget = null; }
                            }
                            return;
                        }
                        if (packet.Input?.Kind == "sas")
                        {
                            if (elevated?.LockedConsole == true &&
                                Volatile.Read(ref _desktopBinding) is { } sasBinding &&
                                sasBinding.DisplayGeneration == packet.DisplayGeneration &&
                                elevated.RequestSecureAttention(sasBinding.Epoch))
                                _recordInputActivity?.Invoke();
                            return;
                        }
                        if (_synthetic && elevated is null)
                        {
                            outcome = null;
                            if (packet.Input is { } fixtureInput) _inputDesktop!.Inject(fixtureInput);
                            else _inputDesktop!.InjectLegacy(packet.Code, packet.Up, packet.X, packet.Y);
                            _recordInputActivity?.Invoke();
                            HostSessionLog.Write($"test_display_input generation={packet.DisplayGeneration}");
                            return;
                        }
                        if (elevated is not null)
                        {
                            long inputEpoch = 0;
                            if (elevated.Desktop is not null)
                            {
                                var binding = Volatile.Read(ref _desktopBinding);
                                if (binding is null || binding.DisplayGeneration != packet.DisplayGeneration) return;
                                inputEpoch = binding.Epoch;
                            }
                            var device = (_displays?.Active ?? _displaySelection)?.Device;
                            if (device != _elevatedDisplay) nextElevatedDisplay = device;
                            // Start the writer reservation while display and input admission
                            // are ordered, then await the pipe after leaving both locks.
                            forwarding = elevated.Send(packet.Input ?? throw new InvalidDataException("Administrator input requires rich input"),
                                _session.Token, inputEpoch, nextElevatedDisplay, _canForwardInput);
                            return;
                        }
                        bool accepted = packet.Input is { } rich
                            ? _inputDesktop!.TryInjectOrdinary(rich)
                            : _inputDesktop!.TryInjectOrdinaryLegacy(packet.Code, packet.Up, packet.X, packet.Y);
                        if (mode != null) outcome = _inputDesktop!.LastTextInjectionOutcome;
                        if (accepted)
                        {
                            _recordInputActivity?.Invoke();
                            if (Interlocked.Exchange(ref _firstInputApplied, 1) == 0)
                                HostSessionLog.Write("input_first_applied");
                        }
                        bool blocked = !accepted;
                        if (blocked != _ordinaryInputBlocked)
                        {
                            _ordinaryInputBlocked = blocked;
                            HostSessionLog.Write(blocked
                                ? "ordinary_input_temporarily_blocked " + WindowsInputPrivilege.ForegroundDiagnostic()
                                : "ordinary_input_restored");
                            if (shellSessionId is not null)
                                ShellBridge.Emit(blocked ? "ordinary-input-blocked" : "ordinary-input-restored", sessionId: shellSessionId);
                        }
                    }

                    try
                    {
                        if (_displays is null) Inject();
                        else if (!_displays.Switch.TryInput(packet.DisplayGeneration, Inject) && Interlocked.Increment(ref _ignoredDisplayInputs) == 1)
                            HostSessionLog.Write("display_input_ignored reason=stale-or-switching");
                    }
                    catch (DisplayTopologyChangedException changed) when (_displays?.TopologyEnabled == true)
                    {
                        _displays.Observe(changed.Displays, () => needRelease = true);
                    }
                    catch (DisplayMetadataUnavailableException) when (_displays?.TopologyEnabled == true)
                    {
                        _displays.MetadataUnavailable(() => needRelease = true);
                    }
                })) throw new AuthenticationException("Input authorization revoked");

            if (needRelease) await ReleaseDisplayInputAsync();

            if (forwarding is not null)
            {
                try
                {
                    if (await forwarding)
                    {
                        outcome = null;
                        _recordInputActivity?.Invoke();
                        _elevatedDisplay = nextElevatedDisplay ?? _elevatedDisplay;
                        if (!_elevatedInputForwarded)
                        {
                            _elevatedInputForwarded = true;
                            HostSessionLog.Write("admin_input_first_forwarded");
                        }
                    }
                }
                catch (Exception error) when (!_session!.IsCancellationRequested && error is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    _failures.Record("admin-input", "input-forward", 0, error);
                    throw;
                }
            }

            if (mode == null) return;
            if (DiagnosticLogSetting.Host.Enabled && outcome is { } result)
                HostSessionLog.Write($"text_injection route={result.Route} reason={result.ReasonCode} target={result.TargetCategory} partial={result.PartialOrAborted}");
            // Serialize with the control loop after releasing admission/display locks.
            // Each input has its own result, even when two failures are identical.
            if (TextInjectionOutcome.Status(outcome, mode, _textResults) is { } status)
                await WriteControlAsync(TextInjectionProtocol.StatusPacket(packet.Sequence, status, _textResults));
        }

        private async Task HandleMicrophoneControlAsync(Packet packet)
        {
            if (packet.Kind == MicrophoneControl.Stop && packet.Sequence != _fixtureMicrophoneRequest &&
                packet.Sequence > 0 && packet.Sequence <= _lastMicrophoneRequest &&
                packet == new Packet(MicrophoneControl.Stop, packet.Sequence))
                return;
            if (!MicrophoneControl.IsRequest(packet, _lastMicrophoneRequest,
                    packet.Kind == MicrophoneControl.Stop
                        ? (_microphoneAvailable ? _fixtureMicrophoneRequest : _lastMicrophoneRequest) : 0))
                throw new InvalidDataException("Invalid microphone control event");
            if (packet.Kind == MicrophoneControl.Start)
            {
                _lastMicrophoneRequest = packet.Sequence;
                if (!_microphoneAvailable)
                    await WriteControlAsync(new(MicrophoneControl.Status, packet.Sequence, Text: GetMicrophoneUnavailable()));
                // Cancellation starts cleanup but does not release the
                // attachment lease. Keep reading desktop controls while it drains.
                else if (!_fixtureMicrophoneWorker.IsCompleted)
                    await WriteControlAsync(new(MicrophoneControl.Status, packet.Sequence, Text: "busy"));
                else
                {
                    await _fixtureMicrophoneWorker;
                    _fixtureMicrophoneLifetime?.Dispose();
                    _fixtureMicrophoneLifetime = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
                    _fixtureMicrophoneRequest = packet.Sequence;
                    _fixtureMicrophoneWorker = RunMicrophoneAsync(packet.Sequence, _fixtureMicrophoneLifetime.Token);
                }
            }
            else _fixtureMicrophoneLifetime?.Cancel();
        }

        private async Task HandleVideoPauseAsync(Packet packet)
        {
            if (!_supportsVideoPause || !VideoPauseProtocol.ValidRequest(packet) ||
                packet.Sequence <= _lastVideoPauseRequest)
                throw new InvalidDataException("Invalid video pause request");
            _lastVideoPauseRequest = packet.Sequence;
            long revision = packet.Up ? -packet.Sequence : packet.Sequence;
            if (packet.DisplayId is null)
                Volatile.Write(ref _videoPauseRevision, revision);
            else if (packet.DisplayGeneration == _displays?.Switch.Generation &&
                     _displayWorkers.TryGetValue(packet.DisplayId, out var displayWorker) && !displayWorker.IsCompleted)
                _independentVideoPause[packet.DisplayId] = revision;
            await WriteControlAsync(VideoPauseProtocol.Response(packet));
        }

        private async Task HandleWallpaperThumbnailRequestAsync(Packet packet)
        {
            if (!_supportsWallpaperThumbnail || !WallpaperThumbnailProtocol.ValidRequest(packet) ||
                packet.Sequence <= _lastWallpaperThumbnailRequest)
                throw new InvalidDataException("Invalid wallpaper thumbnail request");
            _lastWallpaperThumbnailRequest = packet.Sequence;
            var result = await Task.Run(() => WindowsWallpaperThumbnail.TryCapture(packet.Text), _session!.Token);
            if (result is null)
                await WriteControlAsync(WallpaperThumbnailProtocol.Response(packet.Sequence, 0, 0, null, null));
            else
                await WriteControlAsync(WallpaperThumbnailProtocol.Response(packet.Sequence, result.Width, result.Height, result.JpegData, result.Sha256));
        }

        private async Task HandleKeyFrameRequestAsync(Packet packet)
        {
            if (packet.Text == TcpVideoRebindProtocol.Capability)
            {
                if (!_canRebind || _replacement is not null ||
                    packet != new Packet("keyframe-v2", packet.Sequence, Text: TcpVideoRebindProtocol.Capability))
                    throw new InvalidDataException("Invalid video rebind request");
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_session!.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                var fresh = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(5));
                using var slot = attachments?.Register("media-v2", fresh);
                await WriteControlAsync(new(TcpVideoRebindProtocol.Offer, packet.Sequence, Text: fresh.Value));
                var incoming = await Attach(slot, 2048, limit.Token);
                _replacementOwner!.Connection = incoming;
                if (incoming.First != new Packet("media-v2", Text: fresh.Value) ||
                    !fresh.Consume(incoming.First.Text, DateTimeOffset.UtcNow))
                    throw new AuthenticationException("Invalid video rebind ticket");
                if (incoming.Socket is { } socket) socket.SendBufferSize = 64 * 1024;
                await Wire.Write(incoming.Stream, new Packet("media-approved-v2"), limit.Token);
                Volatile.Write(ref _replacement, new TcpTlsVideoChannel(incoming.Stream, _displayVersion != 0, _video is not null));
                HostSessionLog.Write("video_rebind attached");
            }
            if (packet.HevcHdr && _hevcHdr) Interlocked.Exchange(ref _disableHdr, 1);
            if (packet.Hevc && _capabilities.Contains(MediaProtocol.Hevc))
                Interlocked.Exchange(ref _disableHevc, 1);
            if (packet.Av1 && _capabilities.Contains(MediaProtocol.Av1))
                Interlocked.Exchange(ref _disableAv1, 1);
            Interlocked.Exchange(ref _forceIndependentRgb, 1);
            Interlocked.Exchange(ref _forceKeyFrame, 1);
        }

        private async Task HandlePingAsync(Packet packet, bool progressProbe)
        {
            var source = Volatile.Read(ref _activeRecovered)?.Datagrams ??
                         (_quicBudget != 0 && Volatile.Read(ref _fallbackRequested) == 0 ? _datagrams : null);
            var path = source?.ReadPathStatistics();
            if (_clipboardPullClient is not null && packet.QueryVideoQueue == true)
            {
                long limit = path is { RttMicroseconds: > 0 } live
                    ? _clipboardBudget.Observe(live.RttMicroseconds / 1000d, _queue.Dropped, _clipboardPullClient.DownloadedBytes)
                    : _clipboardBudget.Reset(20 * 1024 * 1024);
                _clipboardPullClient.SetLinkRateCeiling(limit);
            }
            var sendStats = path?.Send;
            if (sendStats is not null)
                sendStats = sendStats with
                {
                    VideoQueueDepth = _queue.Depth,
                    VideoQueueDrops = _queue.Dropped,
                    RttMicroseconds = path is { RttMicroseconds: > 0 } measured ? measured.RttMicroseconds : null
                };
            var queueSample = packet.QueryVideoQueue == true ? new VideoQueueStatistics(_queue.Depth, _queue.Dropped,
                (long)Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _captureBackpressureTicks)).TotalMilliseconds) : null;
            var fallbackReason = packet.QueryVideoQueue == true && sendStats is null ? Volatile.Read(ref _hostFallbackReason) : null;
            var audioQueue = packet.QueryVideoQueue == true && _opusFormat is not null
                ? Volatile.Read(ref _activeAudio)?.ReadSendQueue() : null;
            if (_mediaClock && queueSample is not null)
                queueSample = queueSample with { Clock100Ns = (long)(Stopwatch.GetTimestamp() * (10_000_000d / Stopwatch.Frequency)) };
            await WriteControlAsync(new Packet("pong-v2", packet.Sequence,
                Text: progressProbe ? Interlocked.Read(ref _lastVideoWritten).ToString(CultureInfo.InvariantCulture) : null,
                QuicSend: sendStats, VideoQueue: queueSample,
                VideoFallbackReason: fallbackReason, AudioSendQueue: audioQueue));
        }
    }
}
