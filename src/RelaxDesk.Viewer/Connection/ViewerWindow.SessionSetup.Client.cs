using RelaxDesk.Windows.Viewer;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Diagnostics;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.SharedUI;
using RelaxDesk.Viewer.Diagnostics;
using RelaxDesk.Viewer.Rendering;
using RelaxDesk.Viewer.Verification;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private sealed partial class ConnectionAttemptRunner
    {
        private SessionClient BuildSessionClient(DeviceRelayTransport? relay, VideoSettings? initialVideo,
            VideoProfile? requestedVideoProfile, bool requestVideoScaling, GuestDirectTransport? guest)
        {
            bool temporaryTcp = target.RecoverUdpAfterTcpReconnect && target.Network == NetworkMode.Tcp &&
                previousPin is not null && target.UserName is not null && target.ResumeSignInGrant is null;
            bool recoveryAllowed = window._smoke is null || window._smoke.GatewayAuto || _autoRecoveryTest;
            bool available = guest is null && (target.Network != NetworkMode.Tcp || temporaryTcp) &&
                WindowsQuicDatagrams.ReadTlsProvider() is not null;
            bool canStartQuic = available && target.Network != NetworkMode.Tcp &&
                (recoveryAllowed || window._smoke?.RequireUdp == true);
            bool canRecoverQuic = available && temporaryTcp && recoveryAllowed;
            ViewerSessionLog.Record($"route_policy preferred={(target.RecoverUdpAfterTcpReconnect ? NetworkMode.Auto : target.Network)} network={target.Network} start={canStartQuic} recover={canRecoverQuic}", correlationId: _diagnosticId);
            bool protectVideo = target.Network == NetworkMode.Auto && !target.RgbLossless;

            IQuicDatagrams OpenQuic(IPEndPoint endpoint, X509Certificate2 certificate)
            {
                if (window._smoke?.GatewayProbe == true && _confirmedPort != endpoint.Port)
                {
                    Console.WriteLine($"gateway_quic port={endpoint.Port}");
                    Console.Out.Flush();
                    if (Console.IsInputRedirected &&
                        !string.Equals(Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(),
                            "ready", StringComparison.Ordinal))
                        throw new IOException("Gateway did not confirm QUIC forwarding.");
                    _confirmedPort = endpoint.Port;
                }
                if (_autoRecoveryTest && Interlocked.Increment(ref _quicAttempts) == 1)
                    throw new IOException("Injected initial UDP connection failure");
                if (window._weakProbe is { } probe) return probe.Connect(endpoint, certificate);
                return WindowsQuicDatagrams.Connect(endpoint, certificate);
            }

            bool BootstrapStalled()
            {
                long last = Interlocked.Read(ref _lastPresentation);
                return last != 0 && !Volatile.Read(ref _videoPaused) && _keyRecovery.IsStalled(Stopwatch.GetElapsedTime(last));
            }

            void LargeFrameLost()
            {
                double seconds = _metrics.ReadCounters().ElapsedSeconds;
                _ = window.Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested && !_videoPaused)
                        window.ProtectLargeVideoFrames(seconds);
                });
            }

            void OnControlFallback() => window.Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested) window.ReleaseHeldInputs();
            });

            var reorder = ViewerReorder.FromEnvironment(_connectionPreferences.AdaptiveVideoReorder);
            int ReorderBudget(MediaFrame frame) => reorder.Budget(frame, window._videoSettingsSession,
                Interlocked.Read(ref _lastPresentation), Volatile.Read(ref _videoPaused), _keyRecovery);

            var client = new SessionClient
            {
                ReorderBudget = reorder.WindowMs == 0 ? null : ReorderBudget,
                AdaptiveReorder = reorder.Adaptive,
                VideoReceiveDiagnostic = DiagnosticLogSetting.Viewer.Detailed
                    ? message => ViewerSessionLog.Record(message, correlationId: _diagnosticId) : null,
                RequestKeyFrameRepair = !target.RgbLossless && (canStartQuic || canRecoverQuic),
                RequestPredictionParityBudgetPercent = window._smoke is null && !target.RgbLossless && !target.H264444 && !target.Hevc444
                    ? _connectionPreferences.PredictionParityBudgetPercent : 0,
                VideoBootstrapStalled = protectVideo ? BootstrapStalled : null,
                ProtectControlOnVideoFallback = target.Network == NetworkMode.Auto && relay is null,
                LargeVideoFrameLost = protectVideo && requestVideoScaling ? LargeFrameLost : null,
                RequestTcpVideoRebind = true,
                OfferHevc = _offerHevc,
                OfferHevcHdr = _offerHdr,
                OfferAv1 = _offerAv1,
                AdaptRelayVideo = requestVideoScaling,
                AllowRelayResolutionReduction = requestVideoScaling && window._preferences.AutomaticVideoQuality && window._preferences.AutomaticResolutionReduction,
                RequestedInitialVideoSettings = initialVideo,
                RequestedVideoProfile = requestedVideoProfile,
                RequestEncoderStatus = true,
                RequestVideoPause = true,
                RequestWallpaperThumbnail = window._managedSession && window.ThumbnailMode == ThumbnailSourceMode.Wallpaper,
                AllowLoopbackDirectCandidatesForTests = _localRelayFixture,
                ClientPlatform = "Windows",
                OfferMicrophone = MicrophoneOpusEncoder.IsPackaged,
                SupportsSystemOpus = SystemAudioOpus.IsPackaged,
                RequestAudioDatagrams = true,
                AudioQuality = window._preferences.AudioQuality,
                DeflateOnly = target.RgbLossless,
                OfferLosslessRgbTiles = (target.RgbLossless || target.HybridTextRefinement) && window._smoke?.BitmapProbeRgbFullFrames != true,
                OfferH264444 = _highChroma is not null,
                OfferHevc444 = _hevc444 is not null,
                OfferChromaFfmpegBackend = target.ChromaBackend == ChromaBackendPreference.FfmpegSubprocess,
                OfferHybridTextRefinement = target.HybridTextRefinement && _highChroma is null && _hevc444 is null,
                OfferH264444SixThreads = H264444Codec.CanUseSixThreads,
                OfferH264444ShortGop = window._smoke?.BitmapProbeChromaShortGop == true,
                Transport = (ISessionTransport?)guest ?? window._smoke?.BitmapProbeTransport ?? relay,
                AddressPreference = guest is null ? target.AddressPreference : AddressFamilyPreference.PreferIPv6,
                PathPreference = guest is null ? target.PathPreference : ConnectionPathPreference.Automatic,
                RequiredDirectEndpoint = target.RequiredDirectEndpoint,
                ResumeSignInGrant = target.ResumeSignInGrant,
                AdditionalDirectEndpoints = guest is null ? target.AdditionalDirectEndpoints : [],
                DeviceProfileId = target.DeviceProfileId,
                DirectPathCache = guest is null ? ApprovedDirectPathCache.Desktop : null,
                RequestTotp = window.RequestTotpCode,
                OpenIceVideo = relay is null ? null : preference => LibjuiceIceVideoPath.TryOpen(preference),
                OpenRecoveryIceVideo = relay is null ? null : (preference, attempt) => LibjuiceIceVideoPath.TryOpen(preference, stunAttempt: attempt),
                RecoverDirectQuicAfterTcpReconnect = canRecoverQuic,
                RecoverIceAfterTcpReconnect = canRecoverQuic && relay is not null && LibjuiceIceVideoPath.Available,
                RequestedFeatures = target.Features,
                RequestPointerCompression = true,
                RequestPointerSync = window._requestPointerSyncForVerification,
                RequestClipboardTextWrite = true,
                RequestTextInjectionPolicy = true,
                RequestVideoScaling = requestVideoScaling,
                RequestClipboardRecovery = true,
                RequestAudioRecovery = true,
                RequestFileRecovery = true,
                RequestControlFallback = true,
                RequestDirectControlMigration = true,
                ControlTrafficCounters = _controlCounters,
                ControlFallbackCommitted = OnControlFallback,
                RequestClipboardImagePull = window._fileClipboardVerificationFactory is null,
                RequestClipboardPull = window._fileClipboardVerificationFactory is null,
                RequestQuicRecovery = recoveryAllowed,
                RequestQuicFile = canStartQuic,
                RequestQuicAttachments = canStartQuic,
                RequestQuicControl = (canStartQuic || canRecoverQuic) && target.UserName is not null && window._smoke is null,
                Network = guest is null ? target.Network : NetworkMode.Tcp,
                OpenDeviceKey = target.FullControl ? window._sessionDeviceKeyForVerification ?? WindowsDeviceKey.Open : null,
                ConnectRelayQuic = canStartQuic && guest is null ? WindowsQuicDatagrams.ConnectRelay : null,
                ConnectQuic = canStartQuic || canRecoverQuic ? OpenQuic : null,
                RequestedDisplayVersion = target.DisplayVersion,
                RequestedVideoVersion = VideoSettingsProtocol.Version
            };
            client.ConnectionStepChanged += step =>
            {
                _networkDiagnostics.RecordConnectionStep(step);
                ViewerSessionLog.Record($"connection_step={step}", correlationId: _diagnosticId);
            };
            client.IceRecoveryDiagnostic += message =>
            {
                _networkDiagnostics.RecordIceDiagnostic(message);
                ViewerSessionLog.Record(message, correlationId: _diagnosticId);
            };
            client.PhaseChanged += phase =>
            {
                _attemptStage = phase switch
                {
                    ConnectionPhase.Authenticating => "authenticating",
                    ConnectionPhase.AwaitingApproval => "awaiting-approval",
                    ConnectionPhase.Negotiating => "negotiating",
                    ConnectionPhase.Connected => "session-setup",
                    _ => "connect"
                };
                if (ReferenceEquals(window._session, _cancellation) && !_cancellation.IsCancellationRequested)
                    window.SetConnectionPhase(phase);
            };
            return client;
        }

        private async Task ConnectSessionClientAsync()
        {
            if (_codecPreference == VideoCodecPreference.Hevc && !_offerHevc ||
                _codecPreference == VideoCodecPreference.Av1 && !_offerAv1)
                throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
            LocalizedText.Bind(window.status, "Text", "Viewer.StatusConnecting");
            using var connecting = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
            connecting.CancelAfter(TimeSpan.FromSeconds(75));
            try
            {
                if (target.UserName is not null)
                {
                    string endpoint = new ConnectionEndpoint(target.Host, target.Port).ToString();
                    string trustedPin = previousPin ?? target.Pin;
                    if (target.Relay is { } relayRoute && trustedPin.Length != 0 && !relayRoute.MatchesFingerprint(trustedPin))
                        throw new AuthenticationException("The device directory fingerprint differs from the saved Host fingerprint.");
                    string? credential = null;
                    if (!App.VerificationMode && target.Relay is null)
                    {
                        try { credential = PasswordLoginSettings.ReadDeviceCredential(endpoint); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        { ViewerSessionLog.Record("device-credential-read-failed", error); }
                    }
                    async Task<bool> Confirm(string presented, CancellationToken ct)
                    {
                        if (window._smoke?.SavedUserName is not null) return false;
                        if (target.Relay is { } route && !route.MatchesFingerprint(presented)) return false;
                        if (!await window.ConfirmPasswordServer(presented, ct)) return false;
                        try { PasswordLoginSettings.SaveServerPin(target.Relay is { } device ? RelayStorageKey(device) : endpoint, presented); }
                        catch (Exception error) when (CredentialError(error)) { ViewerSessionLog.Record("server-pin-save-failed", error); }
                        return true;
                    }
                    await _connection.ConnectWithPassword(target.Host, target.Port, trustedPin,
                        target.UserName, target.Token, Confirm, connecting.Token, reconnectOnly: previousPin is not null,
                        deviceCredential: credential,
                        confirmTakeover: ct => _bitmapProbe is null ? window.ConfirmSessionTakeover(ct) : Task.FromResult(false),
                        confirmRdpTakeover: ct => _bitmapProbe is null ? window.ConfirmSessionTakeover(ct, "Admission.RdpTakeoverBody") : Task.FromResult(false));
                    if (!App.VerificationMode && target.Relay is null && _connection.IssuedDeviceCredential is { } issued)
                    {
                        try { PasswordLoginSettings.SaveDeviceCredential(endpoint, issued); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        { ViewerSessionLog.Record("device-credential-save-failed", error); }
                    }
                }
                else if (previousPin is not null) await _connection.ConnectByPinnedApproval(target.Host, target.Port, previousPin, connecting.Token);
                else if (target.Strict) await _connection.Connect(target.Host, target.Port, target.Pin, target.Token, connecting.Token);
                else await _connection.ConnectByApproval(target.Host, target.Port, connecting.Token);

                if (_codecPreference == VideoCodecPreference.Av1 && !_connection.Capabilities.Contains(MediaProtocol.Av1) ||
                    _codecPreference == VideoCodecPreference.Hevc && !_connection.Capabilities.Contains(MediaProtocol.Hevc) ||
                    _codecPreference == VideoCodecPreference.H264 && !_connection.Capabilities.Contains("h264"))
                    throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
            }
            catch (OperationCanceledException error) when (!_cancellation.IsCancellationRequested)
            {
                throw new IOException("Timed out waiting for Host connection/approval", error);
            }
        }

        private async Task StartSessionComponentsAsync(int? initialAutomaticHeight)
        {
            if (_bitmapProbe?.ExpectsRgbDelta == true && !_connection.SupportsLosslessRgbDelta)
                throw new InvalidDataException("The bitmap probe requires negotiated RGB delta support");
            if (window._smoke?.BitmapProbeFrameRate is int requestedRate)
            {
                var agreed = _connection.VideoSettings ?? throw new InvalidDataException("The bitmap probe requires negotiated video settings for --fps");
                Console.WriteLine($"bitmap_probe_rate requested_fps={requestedRate} negotiated_fps={agreed.FramesPerSecond} target_bitrate={agreed.Bitrate}");
            }
            if (window._managedComputer) window._managedSessionFingerprint = _connection.VerifiedFingerprint;
            _established = true;
            _connectedAt = Stopwatch.GetTimestamp();
            onConnected();
            if (_videoSettingsTest) _cancellation.CancelAfter(TimeSpan.FromSeconds(12));
            if (_bitmapProbe is not null) _cancellation.CancelAfter(TimeSpan.FromSeconds(45));
            window.token.Clear();

            var permissionGate = new AccessGate();
            permissionGate.Approve(_connection.Features);
            _permissionGate = permissionGate;
            window._sessionPermissions = permissionGate;
            window._inputVersion = _connection.InputVersion;
            window._inputAuthorized = true;
            if (_bitmapProbe is not null)
            {
                window._inputAuthorized = false;
                foreach (string feature in SessionCapabilities.All) permissionGate.RevokeFeature(feature);
            }
            window._lockedConsoleInput = _connection.SupportsLockedConsoleSas;
            if (window._lockedConsoleInput || _connection.SignInGrant.HasValue) window._reconnectCover?.ClearFrame();
            window.StartDisplaySession(_connection);
            ViewerSessionLog.Record($"video_transport={_connection.Video.TransportName} key_repair={_connection.KeyFrameRepair} striped_parity={_connection.PredictionParityBudgetPercent} adaptive_reorder={_connection.AdaptiveReorder}",
                correlationId: _diagnosticId);
            window.BeginVideoSettings(_connection, _connectionPreferences with { RgbLossless = target.RgbLossless, H264444 = target.H264444 },
                initialAutomaticHeight);

            _controlTraffic = new(_connection.Control, leaveOpen: true, sharedCounters: _controlCounters);
            _fileTraffic = _connection.Data is null ? null : new(_connection.Data, sharedCounters: _fileCounters);
            var clipboardCounters = new TrafficAccountingCounters();
            _clipboardTraffic = _connection.ClipboardData is null ? null : new(_connection.ClipboardData, sharedCounters: clipboardCounters);
            _audioTraffic = _connection.AudioData is null ? null : new(_connection.AudioData, sharedCounters: _audioCounters);
            if (_fileTraffic is not null && _bitmapProbe is null)
            {
                await window.StartFileSession(_connection, _fileTraffic, _cancellation.Token, error =>
                {
                    if (_connection.SupportsFileRecovery) _initialFileFailure.TrySetResult(error);
                    else Failed("file", "file-read", error);
                });
                if (_connection.SupportsFileRecovery) _fileFailureWatch = WatchFileFailureAsync();
                if (App.VerificationMode) window._fileConnectionForVerification?.Invoke(_connection);
            }
            _clipboardOffers = _clipboardTraffic is null || _bitmapProbe is not null ? null :
                window.StartRichClipboard(_connection, _clipboardTraffic, clipboardCounters, permissionGate, _cancellation.Token, _localRelayFixture);
            window.StartAudio(_connection, _audioTraffic, permissionGate, _metrics, _cancellation.Token);
            window._updateVideoPause = UpdateVideoPause;
            UpdateVideoPause();
            window._sessionSupportsMicrophone = _bitmapProbe is null && _connection.SupportsMicrophone;
            window._microphone.Status = window._sessionSupportsMicrophone ? "Microphone.Off" : ViewerMicrophone.StatusResource(_connection.MicrophoneUnavailable);
            window._microphoneConnection = _connection;
            window.RefreshMicrophoneMenu();

            long initialCoalescedMoves = window._outgoing.CoalescedMoves;
            long initialDroppedPointerMoves = Interlocked.Read(ref window._droppedPointerMoves);
            string? AttachmentPaths()
            {
                bool files = window._fileClient?.Active == true && permissionGate.Allows(SessionCapabilities.FileTransfer);
                bool clipboard = window._richClipboardSession is { Completion.IsCompleted: false, FileFallbackActive: false } &&
                    ClipboardFormats.Granted(permissionGate).Any;
                bool audio = window._audioSession is { Completion.IsCompleted: false } && permissionGate.Allows(SessionCapabilities.SystemAudio);
                if (!files && !clipboard && !audio) return null;
                string Label(SessionPath path) => SessionPaths.Label(path, Strings.Get("Viewer.PathDirect"), includeTransport: true);
                return Strings.Format("Viewer.AttachmentPaths", files ? Label(_connection.FilePath) : "—",
                    clipboard ? Label(_connection.ClipboardPath) : "—", audio ? Label(_connection.AudioPath) : "—");
            }
            ViewerAudioStatistics? AudioStatistics()
            {
                if (window._audioSession is not { Completion.IsCompleted: false } sound) return null;
                var udp = _connection.AudioUsesDatagrams ? _connection.AudioDatagrams?.ReadStatistics() : null;
                string protocol = udp is not null ? "QUIC Datagram" :
                    _connection.AudioRecoveryCount == 0 && _connection.AudioUsesQuic ? "QUIC Stream" : "TCP/TLS";
                return new(sound, _connection.SystemAudioOpusBitrate == 0 ? "PCM" : "Opus", protocol,
                    sound.PayloadBytes, sound.LateFrames,
                    sound.BufferedFrames * 1000d / AudioProtocol.Rate + (udp?.BufferedMs ?? 0),
                    sound.DeviceRecoveries, _connection.AudioRecoveryCount, _connection.HostAudioQueue);
            }

            window.BeginStatistics(() =>
            {
                string transport = _connection.Video.TransportName;
                return new(_metrics.Snapshot(_decoded.Dropped + Interlocked.Read(ref _skipped), _decoded.Depth),
                    Volatile.Read(ref _receivedFrames), Interlocked.Read(ref _gpuFrames), Interlocked.Read(ref _cpuFrames),
                    Interlocked.Read(ref _readbackBytes), Volatile.Read(ref _rendererGenerations), transport, _connection.VideoFallback,
                    _connection.ReadVideoNetworkStatistics(), _connection.HostVideoQueue, window._outgoing.Depth,
                    window._outgoing.CoalescedMoves - initialCoalescedMoves, _connection.VideoTransportRevision,
                    Interlocked.Read(ref window._droppedPointerMoves) - initialDroppedPointerMoves,
                    Volatile.Read(ref window._viewportVideoWidth), Volatile.Read(ref window._viewportVideoHeight),
                    _connection.ReadConfirmedPaths(), AttachmentPaths(), AudioStatistics(), KeyframeRequests: Volatile.Read(ref _keyframeRequests), Latency: _connection.Latency,
                    PacketLossPercent: _connection.PacketLossPercent,
                    NetworkDiagnostics: _networkDiagnostics.Snapshot(_connection.ReadSessionPaths(), _connection.ReadConfirmedPaths(), _connection.VideoFallback));
            }, new(_connection.DirectControlEndpoint?.ToString() ?? window.SessionEndpoint, DateTimeOffset.UtcNow,
                DiagnosticCorrelation.Current, target.UserName is null ? Strings.Get("Viewer.AuthModeApproval") : Strings.Get("Viewer.AuthModePassword"),
                _connection.InputVersion, _connection.DisplayVersion, _connection.VideoVersion, [.. _connection.Features]));

            SessionPaths? observedPaths = null, confirmedPaths = null;
            window._toolbarStatisticsSource = () =>
            {
                string transport = _connection.Video.TransportName;
                var paths = _connection.ReadSessionPaths();
                var confirmed = _connection.ReadConfirmedPaths();
                if (paths != observedPaths || confirmed != confirmedPaths)
                {
                    confirmedPaths = confirmed;
                    observedPaths = paths;
                    ViewerSessionLog.Record(FormattableString.Invariant(
                        $"adaptive_path requested={target.Network} fallback={_connection.VideoFallback ?? "none"} after_connect_ms={Stopwatch.GetElapsedTime(_connectedAt).TotalMilliseconds:F0} video_path={confirmed?.Video.ToString() ?? "unknown"} control_path={paths.Control} current_video={paths.Video}"),
                        correlationId: _diagnosticId);
                }
                return new(_metrics.ReadCounters(), transport, _connection.VideoTransportRevision,
                    Volatile.Read(ref _latestControlRtt), paths, AttachmentPaths(), _connection.Latency, _connection.PacketLossPercent);
            };

            LocalizedText.Bind(window.status, "Text", "Viewer.StatusAuthorized");
            window.ShowConnectedView(true);
            window._sessionToolbar?.SetScreenRefresh(RequestManualRefresh);
            window._sessionToolbar?.SetCaptureThumbnail(_connection.SignInGrant.HasValue || window.ManualThumbnailFrame is null
                ? null
                : () =>
                {
                    Interlocked.Exchange(ref window._captureManualThumbnailPending, 1);
                    RequestManualRefresh();
                });
            window._supportsTextInjectionPolicy = _connection.SupportsTextInjectionPolicy;
            if (_connection.SupportsWallpaperThumbnail && window.ThumbnailMode == ThumbnailSourceMode.Wallpaper)
                window._outgoing.TryWrite(WallpaperThumbnailProtocol.Request(Interlocked.Increment(ref window._sequence), window.KnownWallpaperSha256));
            if (target.FullScreen && !window._fullScreen) window.ToggleFullScreen();
            if (previousPin is not null) window._outgoing.TryWrite(new("keyframe-v2", ++window._sequence));
            window._independentDisplayClient = _connection;
            window._independentDisplayClock = Stopwatch.GetTimestamp();
        }

    }
}
