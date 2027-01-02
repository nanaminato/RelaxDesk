using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Localization;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Transport;
using RelaxDesk.Windows.Viewer;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private void Disconnect()
    {
        _disconnecting = true;
        _video.Surface.ReleaseInputCapture();
        if (_current is { } attempt) _ = attempt.Disconnect();
        else _lifetime?.Cancel();
    }

    private async Task<int> Connect(string host, int port, SmokeRequest? smoke, Action? authorized = null)
    {
        using var lifetime = new CancellationTokenSource();
        await using var log = smoke is null ? new DesktopSessionLog(_library) : null;
        DesktopIdentity? identity = null;
        var recovery = new ViewerRecovery();
        string failureStage = "connect";
        DesktopAttempt.Still? still = null;
        Dictionary<string, DisplayWindows.Layout>? splitLayout = null;
        SignInHandoff? handoff = null;
        bool endAfterSignIn = false;
        var preferred = smoke is not null ? NetworkMode.Tcp : _network.SelectedIndex switch
        {
            1 => NetworkMode.Tcp, 2 => NetworkMode.Udp, _ => NetworkMode.Auto
        };
        var initial = ReadDraft();
        bool standard = smoke is null && !initial.RgbLossless && !initial.H264444 && !initial.Hevc444;
        var codec = standard ? initial.CodecPreference : VideoCodecPreference.Auto;
        bool offerHevc = false, offerAv1 = false, offerHdr = false;
        H264444Codec? h264Chroma = null;
        Hevc444Codec? hevcChroma = null;
        var requested = initial;
        SavedComputer? preferencesOwner = null;
        bool temporaryTcp = false, requiresTcp = false, routeChanged = false;
        var password = _password.Text ?? "";
        bool savePassword = password.Length != 0 && _remember.IsChecked == true && _savePassword.IsChecked == true;
        bool saveFailed = false;
        Guid? usedCredential = null;
        Guid? selectedHost = null;
        _password.Text = "";
        var user = _user.Text?.Trim() ?? "";
        DeviceRelayTarget? route = null;
        string? relayMismatch = null;
        string? approved = null;
        _lifetime = lifetime;
        _disconnecting = false;
        _terminalNotice = false;
        _lastErrorDetails = null;
        try
        {
            initial.Validate();
            bool preferChroma = initial.AutoCodecPriority == AutoCodecPriority.HighChromaFirst &&
                codec == VideoCodecPreference.Auto && !initial.RgbLossless && !initial.HybridTextRefinement;
            if (smoke is null && (initial.Hevc444 || preferChroma))
                hevcChroma = await Task.Run(() => Hevc444Codec.Probe(true, lifetime.Token, initial.ChromaBackend), lifetime.Token);
            if (smoke is null && (initial.H264444 || initial.Hevc444 || preferChroma))
                h264Chroma = await Task.Run(() => H264444Codec.Probe(true, lifetime.Token, initial.ChromaBackend), lifetime.Token);
            if (standard && initial.DecodeMode != VideoDecodeMode.Software && initial.EncoderPreference != VideoEncoderPreference.SoftwareOnly)
            {
                if (codec is VideoCodecPreference.Auto or VideoCodecPreference.Hevc)
                    offerHevc = await Task.Run(H264Decoder.CanDecodeHevc, lifetime.Token);
                offerHdr = offerHevc && initial.Gpu && !initial.HybridTextRefinement &&
                    H264Decoder.HasHdrOutput(this.TryGetPlatformHandle()?.Handle ?? 0) &&
                    await Task.Run(H264Decoder.CanDecodeHdr, lifetime.Token);
                if (initial.AutoCodecPriority is not (AutoCodecPriority.HevcH264 or AutoCodecPriority.H264Hevc) &&
                    codec is VideoCodecPreference.Auto or VideoCodecPreference.Av1)
                    offerAv1 = await Task.Run(H264Decoder.CanDecodeAv1, lifetime.Token);
            }
            lifetime.Token.ThrowIfCancellationRequested();
            if (codec == VideoCodecPreference.Hevc && !offerHevc ||
                codec == VideoCodecPreference.Av1 && !offerAv1)
                throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
            if (smoke is null && host.Length == 0)
            {
                _status.Text = Strings.Get("Desktop.Resolve");
                route = _draftRelay ?? throw new InvalidDataException("Missing Relay target");
                host = route.DeviceId;
            }
            while (true)
            {
                log?.Record(SessionEvent.Connecting);
                try { return await RunAttempt(); }
                catch (Exception error) when (smoke is null && !_disconnecting && approved is not null &&
                    !lifetime.IsCancellationRequested)
                {
                    _weakProbe?.Interrupted(error);
                    if (endAfterSignIn)
                    {
                        _status.Text = Strings.Get("Desktop.LoginEnded");
                        return 0;
                    }
                    bool signingIn = handoff is not null;
                    var decision = recovery.Evaluate(error, true, true, signingIn, requiresTcp, routeChanged,
                        relay: signingIn ? handoff!.Relay is not null : route is not null);
                    if (!decision.Allowed) throw;
                    if (decision.Transport.ForceTcp && preferred == NetworkMode.Auto) temporaryTcp = true;
                    var delay = recovery.Schedule(error, signingIn);
                    var remaining = ConnectionRecovery.RecoveryWindow - recovery.Elapsed;
                    if (delay is null || remaining <= TimeSpan.Zero) throw;
                    log?.Record(SessionEvent.Retrying, error);
                    lifetime.CancelAfter(remaining);
                    var retryDetail = signingIn
                        ? Strings.Format("Desktop.WaitLogin", recovery.Retry)
                        : Strings.Format("Ui.ConnectionLifecycle.Text486", Math.Max(1, (int)Math.Ceiling(delay.Value.TotalSeconds)), recovery.Retry, ConnectionRecovery.MaximumRetries);
                    _status.Text = retryDetail;
                    _screens.Children.Clear();
                    BeginReconnect(signingIn, still, retryDetail);
                    still = null;
                    await Task.Delay(delay.Value, lifetime.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            log?.Record(SessionEvent.Cancelled);
            _status.Text = lifetime.IsCancellationRequested && !_disconnecting ? Strings.Get("Desktop.RecoveryTimeout") : Strings.Get("Desktop.Disconnected");
            return smoke is null && (!lifetime.IsCancellationRequested || _disconnecting) ? 0 : 1;
        }
        catch (Exception error)
        {
            _terminalNotice = error is RemoteSessionEndedException;
            if (!_terminalNotice)
                _lastErrorDetails = ConnectionErrorDetails.Capture(error, relayMismatch is null ? failureStage : "authenticating", log?.ActivityId);
            log?.Record(SessionEvent.Failed, error);
            _status.Text = relayMismatch ?? DescribeConnectionError(error);
            if (smoke is not null) Console.Error.WriteLine(error.GetType().Name + " " + error.StackTrace);
            return 1;
        }
        finally { EndReconnect(); _lifetime = null; identity?.Dispose(); log?.Record(SessionEvent.Finished); }

        void SaveSelection()
        {
            if (preferencesOwner is null) return;
            try
            {
                if (preferencesOwner.Preferences != requested)
                    preferencesOwner = _library.SaveProfile(preferencesOwner, preferencesOwner with { Preferences = requested });
            }
            catch (Exception error) when (CredentialError(error))
            {
                preferencesOwner = null;
                saveFailed = true;
                _status.Text = Strings.Get("Devices.StorageError");
            }
        }

        async Task<int> RunAttempt()
        {
            failureStage = "connect";
            lifetime.Token.ThrowIfCancellationRequested();

            var directory = handoff is null ? route : handoff.Relay;
            var endpoint = new ConnectionEndpoint(host, port);
            SavedComputer? LoadLogin()
            {
                var current = smoke is null ? _library.Load().SingleOrDefault(item => DesktopLibrary.Matches(item, endpoint, route)) : null;
                if (current?.Relay is { } known && known.Directory != route?.Directory)
                    throw new System.Security.Authentication.AuthenticationException("Relay settings changed");
                if (usedCredential is not null && current?.CredentialId != usedCredential)
                    throw new System.Security.Authentication.AuthenticationException("Saved password changed");
                if (approved is not null && (selectedHost != current?.Id || current is not null && current.VerifiedHostFingerprint != approved))
                    throw new System.Security.Authentication.AuthenticationException("Saved identity changed");
                return current;
            }
            // Guest route discovery may start ICE before the desktop handshake.
            // Check revocation before contacting the directory and again after discovery.
            var profile = LoadLogin();
            var preference = handoff?.Preference ?? profile?.PathPreference ?? ConnectionPathPreference.Automatic;
            using var guest = await ViewerGuestRoute.Open(directory, preference, WindowsDeviceKey.OpenDesktopViewer, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            var relay = guest is null ? directory : null;
            var saved = LoadLogin();
            var preview = smoke is null && (saved is not null || _remember.IsChecked == true)
                ? PreviewMode : ThumbnailSourceMode.Off;
            bool requestWallpaper = preview == ThumbnailSourceMode.Wallpaper;
            Task pendingWallpaper = Task.CompletedTask;
            long connectedAt = 0;
            _videoSlot.Child = _video;
            _video.IsVisible = true;
            var surface = _video.Surface;
            DesktopAttempt? active = null;
            DisplaySelection? selection = null;
            SavedComputer? displayOwner = null;
            var defaults = initial;
            var reorder = ViewerReorder.FromEnvironment(defaults.AdaptiveVideoReorder);
            bool available = guest is null && preferred != NetworkMode.Tcp && WindowsQuicDatagrams.ReadTlsProvider() is not null;
            bool startQuic = available && !temporaryTcp;
            bool auto = preferred == NetworkMode.Auto && startQuic;
            bool recover = available && temporaryTcp;
            using var transport = relay is null ? null : new DeviceRelayTransport(relay, handoff is null ? saved?.AdditionalDirectoryAliases : null)
                { OpenViewerKey = WindowsDeviceKey.OpenDesktopViewer };
            using var client = new SessionClient
            {
                ClientPlatform = "Windows",
                Transport = (ISessionTransport?)guest ?? transport,
                DeviceProfileId = saved?.Id ?? Guid.Empty,
                DirectPathCache = guest is null && handoff is null && saved is not null ? ApprovedDirectPathCache.Desktop : null,
                ResumeSignInGrant = handoff?.Grant,
                RequiredDirectEndpoint = handoff is null ? profile?.RequiredDirectEndpoint : handoff.Endpoint,
                AddressPreference = guest is null ? profile?.AddressPreference ?? default : default,
                AdditionalDirectEndpoints = guest is not null || handoff is not null ? null :
                    profile is { Relay: not null, Endpoint: { } direct }
                        ? [direct, .. profile.AdditionalEndpoints ?? []] : profile?.AdditionalEndpoints,
                PathPreference = preference,
                ConnectRelayQuic = startQuic && relay is not null ? WindowsQuicDatagrams.ConnectRelay : null,
                OpenIceVideo = handoff is not null || relay is null ? null : preference => LibjuiceIceVideoPath.TryOpen(preference),
                OpenRecoveryIceVideo = handoff is not null || relay is null ? null :
                    (preference, index) => LibjuiceIceVideoPath.TryOpen(preference, stunAttempt: index),
                Network = guest is not null || temporaryTcp || !available && preferred == NetworkMode.Auto ? NetworkMode.Tcp : preferred,
                ConnectQuic = !available ? null : _weakProbe is null ? WindowsQuicDatagrams.Connect : _weakProbe.Connect,
                RequestQuicRecovery = auto || recover,
                RecoverDirectQuicAfterTcpReconnect = recover,
                RecoverIceAfterTcpReconnect = handoff is null && recover && relay is not null && LibjuiceIceVideoPath.Available,
                RequestControlFallback = smoke is null,
                RequestDirectControlMigration = guest is null && smoke is null && handoff is null,
                RequestQuicControl = available,
                RequestQuicFile = startQuic,
                RequestQuicAttachments = startQuic,
                RequestFileRecovery = true,
                RequestAudioRecovery = true,
                RequestAudioDatagrams = true,
                SupportsSystemOpus = smoke is null && SystemAudioOpus.IsPackaged,
                RequestEncoderStatus = smoke is null,
                RequestVideoScaling = smoke is null,
                RequestVideoPause = smoke is null,
                RequestedVideoProfile = smoke is null ? DesktopVideoOptions.Profile(initial) : null,
                RequestedInitialVideoSettings = smoke is null
                    ? (requested.AutomaticVideoQuality
                        ? AutomaticVideoQuality.Initial(requested.FramesPerSecond, requested.Bitrate, 1,
                            requested.AutomaticResolutionReduction, requested.AutomaticQualityPreference)
                        : DesktopVideoOptions.Settings(requested))
                    : null,
                AudioQuality = defaults.AudioQuality,
                OfferHevc = offerHevc,
                OfferHevcHdr = offerHdr,
                OfferAv1 = offerAv1,
                DeflateOnly = initial.RgbLossless,
                OfferH264444 = h264Chroma is not null,
                OfferH264444SixThreads = H264444Codec.CanUseSixThreads,
                OfferHevc444 = hevcChroma is not null,
                OfferChromaFfmpegBackend = initial.ChromaBackend == ChromaBackendPreference.FfmpegSubprocess,
                OfferLosslessRgbTiles = smoke is null && (initial.RgbLossless || initial.HybridTextRefinement),
                OfferHybridTextRefinement = smoke is null && initial.HybridTextRefinement && h264Chroma is null && hevcChroma is null,
                AdaptRelayVideo = smoke is null && !initial.RgbLossless && h264Chroma is null && hevcChroma is null,
                AllowRelayResolutionReduction = requested.AutomaticVideoQuality && requested.AutomaticResolutionReduction,
                ControlFallbackCommitted = () => Dispatcher.UIThread.Post(() =>
                {
                    if (active is not null && _current == active) active.Release();
                }),
                RequestTcpVideoRebind = true,
                RequestKeyFrameRepair = available,
                RequestPredictionParityBudgetPercent = available ? defaults.PredictionParityBudgetPercent : 0,
                AdaptiveReorder = reorder.Adaptive,
                ReorderBudget = reorder.WindowMs == 0 ? null : frame => active?.ReorderBudget(frame, reorder) ?? 0,
                LargeVideoFrameLost = smoke is null && preferred == NetworkMode.Auto && !initial.RgbLossless &&
                    h264Chroma is null && hevcChroma is null ? () => active?.LargeFrameLost() : null,
                VideoBootstrapStalled = auto ? () => active?.BootstrapStalled() == true : null,
                ProtectControlOnVideoFallback = auto && relay is null,
                RequestWallpaperThumbnail = requestWallpaper,
                RequestTextInjectionPolicy = smoke is null,
                RequestClipboardPull = smoke is null && _clipboard.IsChecked == true && _clipboardFiles.IsChecked == true,
                RequestClipboardRecovery = smoke is null && _clipboard.IsChecked == true,
                RequestClipboardImagePull = smoke is null && _clipboard.IsChecked == true,
                RequestClipboardTextWrite = smoke is null && _clipboard.IsChecked == true,
                RequestPointerSync = smoke is null,
                RequestPointerCompression = true,
                OfferMicrophone = smoke is null && MicrophoneOpusEncoder.IsPackaged,
                OpenDeviceKey = smoke is null ? () => identity!.Open() : null,
                RequestTotp = ct => Dispatcher.UIThread.InvokeAsync(() => Totp(ct, identity?.Id is not null))
            };
            DisplayWindows? windows = null;
            var networkDiagnostics = new Core.Diagnostics.NetworkDiagnosticRecorder();
            client.ConnectionStepChanged += networkDiagnostics.RecordConnectionStep;
            client.IceRecoveryDiagnostic += networkDiagnostics.RecordIceDiagnostic;
            client.PhaseChanged += phase => Dispatcher.UIThread.Post(() =>
            {
                if (_current != active || active is null || active.Token.IsCancellationRequested) return;
                _status.Text = phase switch
                {
                    ConnectionPhase.Connecting => Strings.Get("Ui.ConnectionLifecycle.Text367"),
                    ConnectionPhase.Authenticating => Strings.Get("Ui.ConnectionLifecycle.Text369"),
                    ConnectionPhase.AwaitingApproval => Strings.Get("Ui.ConnectionLifecycle.Text508"),
                    ConnectionPhase.Negotiating => Strings.Get("Ui.ConnectionLifecycle.Text356"),
                    ConnectionPhase.Connected => Strings.Get("Viewer.StatusAuthorized"),
                    _ => _status.Text
                };
            });
            using var attempt = active = new DesktopAttempt(client, surface, a => Dispatcher.UIThread.Post(a), Ready, smoke?.Frames ?? 0,
                syncClipboard: smoke is null && _clipboard.IsChecked == true)
            {
                SoftwareOnly = smoke is null && initial.DecodeMode == VideoDecodeMode.Software,
                BitmapDisplay = smoke is null && !initial.Gpu,
                CodecPreference = codec,
                RecommendationGop = smoke is null && initial.NetworkRecommendations ? initial.VideoGopSeconds : null,
                VideoSizeChanged = smoke is not null ? null : (width, height) =>
                {
                    if (_current != active || active is null || active.Token.IsCancellationRequested) return;
                    SetFrameSize(width, height);
                },
                RequestedH264444 = initial.H264444,
                Chroma = h264Chroma, HevcChroma = hevcChroma,
                QualityPreference = initial.AutomaticQualityPreference,
                VerticalSync = initial.VerticalSync, ScalingFilter = initial.ScalingFilter, FileRate = initial.FileRate,
                ClipboardFileLimit = saved?.Preferences.ClipboardFileLimit ?? (smoke is null ? _library.ClipboardLimit : initial.ClipboardFileLimit),
                MarkerProbe = _inputMarkerProbe,
                CaptureReconnectFrame = smoke is null && _toolbarActive && _reconnect.Child is null,
                InputBlockedForReconnect = _reconnect.Child is not null,
                AudioSinkForVerification = _weakProbe is null ? null : () => new ContractAudioSink(),
                FrameForVerification = _weakProbe is null ? null : _weakProbe.Frame,
                PongForVerification = _weakProbe is null ? null : _weakProbe.Pong,
                AllowResolutionReduction = requested.AutomaticResolutionReduction,
                AutomaticCeiling = requested.AutomaticVideoQuality ? client.RequestedInitialVideoSettings : null,
                TextStatus = (sequence, status) =>
                {
                    if (_current == active) _textWindow?.Report(sequence, status);
                },
                ResolutionFailed = () =>
                {
                    if (_current == active && active is not null) _ = ResolutionDialog(this, null, active.Token);
                },
                ClipboardLimitExceeded = (count, limit) =>
                {
                    if (active is not null && _current == active && IsVisible && !active.Token.IsCancellationRequested)
                        ShowClipboardLimit(count, limit);
                },
                PasteStarted = (paste, sending) =>
                {
                    if (active is not null && _current == active && IsVisible && !active.Token.IsCancellationRequested)
                        new PasteWindow(this, paste, sending, active.Token).Show(this);
                },
                RemoteFilesAvailable = () =>
                {
                    if (_current != active || active?.Files?.Enabled != true || !_transfer.IsEnabled) return;

                    _fileStatus.Text = Strings.Get("Desktop.FilesAvailable");
                }
            };
            windows = new DisplayWindows(this, attempt,
                remoteShortcuts: () => _shortcuts.SelectedIndex == (int)WindowsShortcutMode.Remote,
                focusToolbar: () => _video.FocusToolbar?.Invoke());
            windows.TrackVisibility();
            using var registration = lifetime.Token.Register(attempt.Stop);
            _current = attempt;
            _status.Text = Strings.Get("Desktop.Connecting");
            ToolTip.SetTip(_stop, Strings.Get("Common.Cancel"));
            if (smoke is null)
            {
                _view = new(requested.Zoom, 0, 0);
                ShowZoom(requested.Zoom);
                attempt.SetViewport(_view);
            }
            attempt.SetVolume(_volume, _audioMuted);
            attempt.Microphone.Select(requested.MicrophoneDeviceId);
            attempt.Microphone.Adjust(requested.MicrophoneGain, requested.MicrophoneMuted);
            surface.InputFocusLost = attempt.Release;
            surface.InputCaptureLost = attempt.ReleaseButtons;
            surface.RenderInvalidated = attempt.Redraw;
            surface.InputBacklogExceeded = attempt.Stop;
            surface.RichInput = attempt.Input;
            surface.PointerMove = attempt.Move;
            surface.PreparePointerAction = keepHeld => IsActive ? attempt.PreparePointerModifiers(keepHeld) : null;
            try
            {
                if (smoke is null)
                {
                    bool usingPending = false;
                    if (password.Length == 0)
                    {
                        try
                        {
                            var pending = _savePassword.IsChecked == true ? _library.PendingPassword(saved, _selectedLogin, user) : null;
                            password = pending ?? _library.ReadPassword(saved, _selectedLogin, user) ?? "";
                            usingPending = savePassword = pending is not null;
                            usedCredential = saved?.CredentialId;
                        }
                        catch (Exception error) when (CredentialError(error)) { password = ""; }
                        if (password.Length == 0)
                        {
                            _status.Text = Strings.Get("Desktop.NoPassword");
                            return 1;
                        }
                    }
                    bool differentUser = saved?.CredentialId is not null && saved.UserName != user;
                    if (differentUser && savePassword)
                    {
                        _status.Text = Strings.Get("Desktop.OtherPassword");
                        return 1;
                    }
                    identity ??= new DesktopIdentity(differentUser ? null : saved, !differentUser && _remember.IsChecked == true);
                    var pin = approved ?? saved?.VerifiedHostFingerprint ?? "";
                    if (route is not null && pin.Length != 0 && !route.MatchesFingerprint(pin))
                        throw new System.Security.Authentication.AuthenticationException("Relay identity changed");
                    bool StillSelected() => !usingPending ||
                        _library.PendingPassword(LoadLogin(), _selectedLogin, user) == password;
                    async Task<bool> ConfirmFirstContact(string presented, CancellationToken ct)
                    {
                        if (route is not null && !route.MatchesFingerprint(presented))
                        {
                            relayMismatch = Strings.Format("Desktop.RelayPinMismatch", route.HostFingerprint, presented);
                            return false;
                        }
                        return await Confirm(presented, ct) && StillSelected();
                    }
                    string? deviceCredential = null;
                    try { deviceCredential = PasswordLoginSettings.ReadDeviceCredential(endpoint.ToString()); }
                    catch (Exception error) when (CredentialError(error)) { }
                    await client.ConnectWithPassword(host, port, pin, user, password,
                        (presented, ct) => Dispatcher.UIThread.InvokeAsync(() => ConfirmFirstContact(presented, ct)),
                        attempt.Token, reconnectOnly: approved is not null,
                        confirmTakeover: approved is not null ? null : ct => ConfirmTakeover(attempt, false, ct),
                        confirmRdpTakeover: approved is not null ? null : ct => ConfirmTakeover(attempt, true, ct),
                        deviceCredential: deviceCredential);
                    if (client.IssuedDeviceCredential is { Length: > 0 } issued)
                    {
                        try { PasswordLoginSettings.SaveDeviceCredential(endpoint.ToString(), issued); }
                        catch (Exception error) when (CredentialError(error)) { }
                    }
                    attempt.Token.ThrowIfCancellationRequested();
                    if (!StillSelected()) throw new System.Security.Authentication.AuthenticationException("Pending login revoked");
                    if (client.SignInGrant is null &&
                        (codec == VideoCodecPreference.Hevc && !client.Capabilities.Contains(MediaProtocol.Hevc) ||
                         codec == VideoCodecPreference.Av1 && !client.Capabilities.Contains(MediaProtocol.Av1) ||
                         codec == VideoCodecPreference.H264 && !client.Capabilities.Contains("h264")))
                        throw new NotSupportedException(Strings.Get("Viewer.CodecUnavailable"));
                    if (approved is null && !differentUser && (saved is not null || _remember.IsChecked == true))
                    {
                        var record = _library.Remember(endpoint, user, client.VerifiedFingerprint, saved, route, identity.Id);
                        identity.Committed();
                        preferencesOwner = record;
                        if (savePassword)
                        {
                            try
                            {
                                usedCredential = _library.SetPassword(record, password);
                                preferencesOwner = record with { CredentialId = usedCredential };
                            }
                            catch (Exception error) when (CredentialError(error)) { saveFailed = true; }
                        }
                        if (_selectedLogin is { } selected && selected.Id == record.Id)
                            preferencesOwner = preferencesOwner is null ? null : preferencesOwner with { Preferences = selected.Preferences };
                        SaveSelection();
                    }
                    displayOwner = differentUser ? null : approved is null ? preferencesOwner : saved;
                    selection = new DisplaySelection(displayOwner?.PreferredDisplay);
                    _changeZoom = percent =>
                    {
                        if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                        requested = VideoExperiencePresets.WithMatchingPreset(requested with { Zoom = percent });
                        LoadDraft(requested);
                        ApplyZoom(percent);
                        SaveSelection();
                    };
                    _saveMic = () =>
                    {
                        if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                        var mic = attempt.Microphone;
                        requested = requested with { MicrophoneDeviceId = mic.DeviceId,
                            MicrophoneGain = mic.Gain, MicrophoneMuted = mic.Muted };
                        _draft = requested;
                        SaveSelection();
                    };
                    _preferredHeight = () => requested.VideoMaximumHeight;
                    _refreshQuality = () => RefreshQuality(attempt, requested, initial, client.SupportsVideoScaling);
                    _changeQuality = (next, target) =>
                    {
                        if (_current != attempt || attempt.Token.IsCancellationRequested) return;
                        var applied = next.AutomaticVideoQuality
                            ? AutomaticVideoQuality.Initial(target.FramesPerSecond, target.Bitrate, target.Generation,
                                next.AutomaticResolutionReduction, next.AutomaticQualityPreference)
                            : target;
                        if (!attempt.RequestQuality(applied, next.AutomaticVideoQuality, next.AutomaticResolutionReduction, next.AutomaticQualityPreference))
                        {
                            _status.Text = Strings.Get("Desktop.NotReady");
                            return;
                        }
                        if (next.AutomaticVideoQuality) attempt.AutomaticCeiling = target;
                        if (requested.Zoom != next.Zoom) ApplyZoom(next.Zoom);
                        requested = next;
                        LoadDraft(next);
                        _status.Text = RequiresReconnect(next, initial)
                            ? Strings.Get("Viewer.PresetReconnectNotice") : Strings.Get("Desktop.QualityRequested");
                        SaveSelection();
                    };
                    selectedHost = saved?.Id ?? identity.Id;
                    if (requestWallpaper && !differentUser && selectedHost is Guid wallpaperId)
                    {
                        string fingerprint = client.VerifiedFingerprint;
                        attempt.WallpaperReceived = (jpeg, digest) =>
                            pendingWallpaper = StoreWallpaper(wallpaperId, fingerprint, jpeg, digest);
                    }
                    if (preview != ThumbnailSourceMode.Off &&
                        !differentUser && selectedHost is Guid desktopId && !client.SignInGrant.HasValue &&
                        !client.SupportsLockedConsoleSas && !client.EndAfterSignIn)
                    {
                        string fingerprint = client.VerifiedFingerprint;
                        attempt.AutomaticThumbnail = preview == ThumbnailSourceMode.Automatic;
                        attempt.ThumbnailReceived = image =>
                            pendingWallpaper = StoreDesktop(attempt, pendingWallpaper, desktopId, fingerprint, preview, image);
                    }
                    approved = client.VerifiedFingerprint;
                    handoff = null;
                    endAfterSignIn = client.EndAfterSignIn;
                    connectedAt = Stopwatch.GetTimestamp();
                    log?.Record(SessionEvent.Connected);
                    EnableStatistics(attempt, client, log!.ActivityId, networkDiagnostics);
                    lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                }
                else
                {
                    if (host != "127.0.0.1" || smoke.Frames is < 1 or > 1800 ||
                        string.IsNullOrEmpty(smoke.Fingerprint) || string.IsNullOrEmpty(smoke.Token)) throw new InvalidDataException();
                    await client.Connect(host, port, smoke.Fingerprint, smoke.Token, attempt.Token);
                }
                if (authorized is not null)
                {
                    attempt.Token.ThrowIfCancellationRequested();
                    authorized();
                    authorized = null;
                }
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                try { await attempt.Run(); }
                catch
                {
                    failureStage = attempt.FailureStage;
                    throw;
                }
                if (smoke is not null)
                {
                    Content = null;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    bool released = GraphicsDiagnostics.Resources().Empty;
                    string renderer = attempt.BitmapFrames == 0 ? "d3d11" : "cpu-or-fallback";
                    bool pass = released && (!smoke.RequireGpu || attempt.BitmapFrames == 0 && attempt.ReadbackBytes == 0) && attempt.Submitted >= smoke.Frames * .9 && attempt.Received == smoke.Frames;
                    Console.WriteLine("viewer_result " + JsonSerializer.Serialize(new
                    {
                        client = "avalonia",
                        pid = Environment.ProcessId,
                        scenario = smoke.RequireGpu ? "gpu" : "compatibility",
                        renderer,
                        received = attempt.Received,
                        submitted = attempt.Submitted
                    }));
                    Console.WriteLine((pass ? "PASS Avalonia " : "FAIL Avalonia ") + $"renderer={renderer} gpu_frames={attempt.Submitted - attempt.BitmapFrames} cpu_frames={attempt.BitmapFrames} full_frame_readback_bytes={attempt.ReadbackBytes} gpu_busy={attempt.Busy} resources_empty={released} received_frames={attempt.Received} " +
                        attempt.Metrics.Report(attempt.Received - attempt.Submitted, 0));
                    return pass ? 0 : 1;
                }
                _status.Text = saveFailed ? Strings.Get("Desktop.SaveUnconfirmed") : Strings.Get("Desktop.Disconnected");
                return 0;
            }
            catch (Exception error) when (connectedAt != 0 && !endAfterSignIn && ConnectionRecovery.IsTransient(error))
            {
                handoff = SignInHandoff.From(client);
                still = attempt.ReconnectFrame;
                if (windows.Count > 0 && handoff is null) splitLayout = windows.SaveLayout();
                throw;
            }
            finally
            {
                log?.Frames(attempt.Received, attempt.Submitted, attempt.BitmapFrames, attempt.Busy);
                if (connectedAt != 0 && attempt.Received > 0 && Stopwatch.GetElapsedTime(connectedAt) >= TimeSpan.FromSeconds(30))
                    recovery.Stable();
                requiresTcp = client.RequiresTcpRecovery;
                routeChanged = attempt.RouteProbe.ChangePending;
                _limitNotice?.Close();
                DisableStatistics();
                await windows.End();
                _textWindow?.Close();
                _secureAttention.IsVisible = false;
                _remoteShortcuts.Hide();
                _sessionMenu.Hide();
                _saveMic = null;
                _changeQuality = null;
                _resizeQuality.Stop();
                _followWindow = false;
                _windowHeight = null;
                _preferredHeight = null;
                _refreshQuality = null;
                _qualityMenu.Items.Clear();
                _changeZoom = null;
                HideRefreshOffer();
                _current = null;
                SetFrameSize(0, 0);
                _capturePreview.IsVisible = false;
                RefreshMicrophone();
                _transfer.IsEnabled = true;
                _cancelTransfer.IsVisible = false;
                _activeTransfer?.Close();
                _activeTransfer = null;
                _fileStatus.Text = "";
                _video.IsVisible = false;
                _displayUnavailable.IsVisible = false;
                surface.RichInput = null;
                surface.PointerMove = null;
                surface.PreparePointerAction = null;
                surface.InputBacklogExceeded = surface.InputFocusLost = surface.InputCaptureLost = surface.RenderInvalidated = null;
                surface.ReleaseInputCapture();
                surface.SetHostPointer(false);
                // The worker has retired. Drop the native child and its last
                // pixels before a new login can attach to the same window.
                _videoSlot.Child = null;
                await pendingWallpaper;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }

            void RememberDisplay(string identity)
            {
                if (displayOwner is null || displayOwner.VerifiedHostFingerprint != approved ||
                    displayOwner.PreferredDisplay == identity) return;
                try { displayOwner = _library.RememberDisplay(displayOwner, identity); }
                catch (Exception error) when (CredentialError(error))
                {
                    saveFailed = true;
                    _status.Text = Strings.Get("Desktop.SaveUnconfirmed");
                }
            }

            void Ready(DisplaySessionInfo? state)
            {
                if (active is null || _current != active || active.Token.IsCancellationRequested || state is null) return;
                if (_reconnect.Child is not null)
                {
                    EndReconnect();
                    active.CaptureReconnectFrame = true;
                    active.InputBlockedForReconnect = false;
                    if (IsActive) _video.Surface.FocusInput();
                }
                _displayUnavailable.IsVisible = state.Unavailable;
                _video.IsVisible = !state.Unavailable;
                _status.Text = state.Unavailable ? Strings.Get("Desktop.DisplayMissing") : active.BitmapFrames > 0 ? Strings.Get("Desktop.Bitmap") : Strings.Get("Desktop.Connected");
                if (saveFailed) _status.Text += Strings.Get("Desktop.SaveWarning");
                _capturePreview.IsVisible = active.ThumbnailReceived is not null && active.BitmapFrames > 0;
                _managerOwner?.UpdateBadges();
                ToolTip.SetTip(_stop, Strings.Get("Desktop.Disconnect"));
                RefreshMicrophone();
                if (smoke is null && !state.Unavailable && (_view.PanX != 0 || _view.PanY != 0))
                    UpdateViewport(_view with { PanX = 0, PanY = 0 });
                _textWindow?.Close();
                windows!.CountChanged = null;
                windows.CloseAll();
                _screens.Children.Clear();
                if (selection?.Presented(state, RememberDisplay) is { } restore &&
                    active.Select(restore, state.Generation)) return;
                bool mixed = state.Displays.Select(item => (item.DpiX, item.DpiY, item.Rotation)).Distinct().Skip(1).Any();
                foreach (var id in state.Allowed)
                {
                    var label = id == "all" ? Strings.Get("Ui.SessionToolbar.Text119") :
                        state.Displays.Single(display => display.Id == id).ToString();
                    var button = SessionItem(new Button { Content = label }, id == state.Selected ? "\uE73E" : "");
                    if (id == "all" && mixed) ToolTip.SetTip(button, Strings.Get("Viewer.MixedDisplayLayout"));
                    button.Click += (_, _) =>
                    {
                        if (_current != active || active.Token.IsCancellationRequested) return;
                        _sessionMenu.Hide();
                        if (id == state.Selected && !state.Unavailable)
                        {
                            if (!active.IsPresented(state.Generation)) return;
                            selection?.Requested(state, id);
                            selection?.Presented(state, RememberDisplay);
                            return;
                        }
                        if (!active.Select(id, state.Generation)) return;
                        _textWindow?.Close();
                        selection?.Requested(state, id);
                        windows.CloseAll();
                        _screens.Children.Clear();
                    };
                    _screens.Children.Add(button);
                }
                var resolution = ResolutionOptions(state, active, windows);
                if (resolution is not null)
                {
                    _screens.Children.Add(new Separator { Height = 1, Margin = new(0, 4) });
                    _screens.Children.Add(resolution);
                }
                var separate = new Avalonia.Controls.Primitives.ToggleButton
                {
                    Content = Strings.Get("Viewer.SeparateDisplayWindows"),
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                if (active.Regions(state).Length > 1)
                {
                    ToolTip.SetTip(separate, Strings.Get("Viewer.SeparateDisplayWindowsTip"));
                    separate.Click += (_, _) =>
                    {
                        if (_current != active || !active.IsPresented(state.Generation)) return;
                        _sessionMenu.Hide();
                        if (windows.Count > 0) windows.CloseAll();
                        else windows.Open(state);
                    };
                    _screens.Children.Add(SessionItem(separate, ""));
                }
                void UpdateSplit()
                {
                    separate.IsChecked = windows.Count != 0;
                    if (resolution is not null) resolution.IsEnabled = windows.Count == 0;
                }
                windows.CountChanged = UpdateSplit;
                if (splitLayout is not null && !state.Unavailable)
                {
                    windows.Open(state, splitLayout);
                    splitLayout = null;
                }
                UpdateSplit();
                if (!state.Unavailable) surface.FocusInput();
            }
        }

    }

    private void RefreshSecureAttention() => _secureAttention.IsVisible = _current?.CanSendSecureAttention == true;


    private static string DescribeConnectionError(Exception error) => error switch
    {
        RemoteSessionEndedException { Reason: SessionEndReason.ReplacedByViewer } => Strings.Get("Admission.Replaced"),
        RemoteSessionEndedException { Reason: SessionEndReason.WindowsLocked } => Strings.Get("Ui.ConnectionLifecycle.Text031"),
        RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionChanged } => Strings.Get("Ui.ConnectionLifecycle.Text027"),
        RemoteSessionEndedException { Reason: SessionEndReason.WindowsDesktopUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text038"),
        RemoteSessionEndedException { Reason: SessionEndReason.InputWorkerUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text037"),
        RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text035"),
        RemoteSessionEndedException { Reason: SessionEndReason.WindowsSessionDisconnected or SessionEndReason.ExternalRdpTookOver } => Strings.Get("Host.DesktopTemporarilyUnavailable"),
        RemoteSessionEndedException { Reason: SessionEndReason.MaximumDuration } => Strings.Get("Session.MaximumDurationReached"),
        RemoteSessionEndedException { Reason: SessionEndReason.InputIdleTimeout } => Strings.Get("Session.InputIdleTimeoutReached"),
        RemoteSessionEndedException => Strings.Get("Ui.ConnectionLifecycle.Text029"),
        NotSupportedException unsupported when unsupported.Message == Strings.Get("Viewer.CodecUnavailable") => unsupported.Message,
        UdpMediaUnavailableException { Reason: UdpMediaFailure.LocalUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text333"),
        UdpMediaUnavailableException { Reason: UdpMediaFailure.HostUnavailable } => Strings.Get("Ui.ConnectionLifecycle.Text034"),
        UdpMediaUnavailableException => Strings.Get("Ui.ConnectionLifecycle.Text286"),
        HostAdmissionException { Reason: "takeover-cancel-v5" } => Strings.Get("Admission.Cancelled"),
        HostAdmissionException { Reason: "admission-busy-v5" } => Strings.Get("Admission.Busy"),
        HostAdmissionException { Reason: "admission-pending-v5" } => Strings.Get("Admission.Pending"),
        HostAdmissionException { Reason: "admission-rdp-takeover-failed-v1" } => Strings.Get("Desktop.RdpError"),
        HostAdmissionException { Reason: "admission-rdp-taken-over-v1" } => Strings.Get("Host.DesktopTemporarilyUnavailable"),
        HostAdmissionException { Reason: "admission-stale-v5" } => Strings.Get("Admission.Stale"),
        HostAdmissionException { Reason: "admission-rate-limited-v5" } => Strings.Get("Admission.RateLimited"),
        HostAdmissionException { Reason: "admission-desktop-unavailable-v5" } => Strings.Get("Host.DesktopTemporarilyUnavailable"),
        HostAdmissionException { Reason: FullControlProtocol.LockedConsoleUnsupported } => Strings.Get("Host.ConsoleAttachUnsupported"),
        HostAdmissionException { Reason: FullControlProtocol.LockedConsoleOccupied } => Strings.Get("Host.ConsoleOccupied"),
        HostAdmissionException { Reason: TotpExchange.Cancelled } => Strings.Get("Admission.Cancelled"),
        HostAdmissionException { Reason: TotpExchange.Rejected } => Strings.Get("Admission.TotpRejected"),
        HostAdmissionException { Reason: FullControlProtocol.InvalidAddressPolicy } => Strings.Get("Devices.FamilyInvalid"),
        HostAdmissionException { Reason: FullControlProtocol.UpdateRequired } => Strings.Get("Admission.UpdateRequired"),
        HostAdmissionException { Reason: VideoSettingsProtocol.PolicyUnavailableKind } => Strings.Get("Admission.VideoPolicyUnavailable"),
        HostConsentRejectedException => Strings.Get("Ui.ConnectionLifecycle.Text028"),
        PasswordLoginRejectedException => Strings.Get("Ui.ConnectionLifecycle.Text150"),
        FullControlInputUnavailableException => Strings.Get("Ui.ConnectionLifecycle.Text036"),
        DirectAddressFamilyUnavailableException => Strings.Get("Devices.FamilyUnavailable"),
        RequiredConnectionPathUnavailableException => Strings.Get("Devices.RequiredPathUnavailable"),
        System.Security.Authentication.AuthenticationException => Strings.Get("Ui.ConnectionLifecycle.Text296"),
        _ => Strings.Format("Desktop.ConnectFailed", error.GetType().Name)
    };

}
