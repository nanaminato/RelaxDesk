using System.Security.Authentication;
using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using Orientation = Android.Widget.Orientation;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    bool HasLanPermission() =>
        (int)Build.VERSION.SdkInt < 37 || CheckSelfPermission(LanPermission) == Permission.Granted;

    void StartPendingAutoConnect()
    {
        if (!foreground || !autoConnectPending || IsFinishing) return;
        autoConnectPending = false;
        StartConnect(useSavedPassword: true);
    }

    void StartConnect(bool useSavedPassword = false)
    {
        if (!foreground || requestingPermission || session is not null || IsFinishing || invalidRelay) return;
        string ip = (hostInput.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ip) || !int.TryParse(portInput.Text, out int port) || port is < 1 or > 65535)
        {
            statusText.Text = AndroidStrings.Get("err_invalid_endpoint");
            return;
        }
        string username = userInput.Text ?? "";
        string password = useSavedPassword
            ? PasswordStore.Load(this, ip, port, username, relayTarget) ?? ""
            : passInput.Text ?? "";
        if (useSavedPassword && password.Length == 0)
        {
            ShowConnectionProgress(false);
            return;
        }
        bool shouldRemember = rememberPassCheck.Checked;
        if (!PasswordVerifier.ValidUserName(username) || password.Length == 0)
        {
            ShowConnectionProgress(false);
            statusText.Text = AndroidStrings.Get("err_invalid_user");
            return;
        }

        var savedRelay = relayTarget is { } route ? ConnectionStore.FindRelay(this, route) : null;
        if (!HasLanPermission() && (relayTarget is null ||
            savedRelay?.PathPreference is ConnectionPathPreference.DirectOnly or ConnectionPathPreference.SpecifiedDirect ||
            !declinedRelayLan && savedRelay is { Fingerprint.Length: > 0,
                PathPreference: ConnectionPathPreference.Automatic }))
        {
            retryAutoAfterPermission = useSavedPassword;
            requestingPermission = true;
            if (useSavedPassword) ShowConnectionProgress(true);
            RequestPermissions([LanPermission], LanRequest);
            return;
        }

        passInput.Text = "";
        if (useSavedPassword)
        {
            rememberPassCheck.Checked = true;
            BeginSessionConnect(ip, port, username, password);
            return;
        }

        if (shouldRemember)
        {
            if (!PasswordStore.TrySaveEncrypted(this, ip, port, username, password, relayTarget))
            {
                // Keystore encryption unavailable: ask user whether to save in plaintext or not save.
                AndroidTheme.CreateDialogBuilder(this)
                    .SetTitle(AndroidStrings.Get("enc_unavail_title"))!
                    .SetMessage(AndroidStrings.Get("enc_unavail_msg"))!
                    .SetCancelable(false)!
                    .SetPositiveButton(AndroidStrings.Get("save_plain"), (_, _) =>
                    {
                        PasswordStore.SavePlaintext(this, ip, port, username, password, relayTarget);
                        BeginSessionConnect(ip, port, username, password);
                    })!
                    .SetNegativeButton(AndroidStrings.Get("dont_save"), (_, _) =>
                    {
                        PasswordStore.Clear(this, ip, port, username, relayTarget);
                        BeginSessionConnect(ip, port, username, password);
                    })!
                    .Show();
                return;
            }
        }
        else
        {
            PasswordStore.Clear(this, ip, port, username, relayTarget);
        }

        BeginSessionConnect(ip, port, username, password);
    }

    void LoadSavedPasswordIfAny()
    {
        if (invalidRelay) return;
        string ip = (hostInput.Text ?? "").Trim();
        string user = (userInput.Text ?? "").Trim();
        if (string.IsNullOrEmpty(ip) || string.IsNullOrEmpty(user) || !int.TryParse(portInput.Text, out int port))
            return;
        string? saved = PasswordStore.Load(this, ip, port, user, relayTarget);
        if (!string.IsNullOrEmpty(saved))
        {
            passInput.Text = saved;
            rememberPassCheck.Checked = true;
        }
    }

    void ClearEditedCredentials()
    {
        autoConnectPending = false;
        passInput.Text = "";
    }

    RemoteDesktopSession PrepareSession(bool retrying = false)
    {
        HideKeyboard();
        sessionMenu?.Dismiss();
        var thumbnailMode = DeviceThumbnailStore.GetMode(this);
        var targetDeviceId = deviceId;
        var prepared = new RemoteDesktopSession
        {
            PictureMode = pictureMode,
            AudioQuality = AudioQualityPreference.Read(this),
            VideoProfile = videoProfile,
            RequestWallpaperThumbnail = targetDeviceId != Guid.Empty && thumbnailMode == ThumbnailSourceMode.Wallpaper,
            KnownWallpaperSha256 = targetDeviceId != Guid.Empty && thumbnailMode == ThumbnailSourceMode.Wallpaper
                ? DeviceThumbnailStore.ReadWallpaperHash(this, targetDeviceId)
                : null
        };
        if (targetDeviceId != Guid.Empty && ApplicationContext is { } appContext)
        {
            prepared.WallpaperThumbnailReceived += (jpeg, sha256) =>
            {
                if (DeviceThumbnailStore.GetMode(appContext) == ThumbnailSourceMode.Wallpaper)
                    _ = Task.Run(() => DeviceThumbnailStore.SaveJpeg(appContext, targetDeviceId, jpeg, sha256));
            };
        }
        prepared.InputSuspended = true;
        prepared.CaptureBeforeRetry = () => FreezeVideoAsync(prepared);
        prepared.ConfigureVideo(videoPreferences);
        session = prepared;
        viewport.ResetPointer();
        cursorView.ApplyStyle(new(RemoteCursorMode.Default));
        prepared.AttachSurface(foreground ? activeSurface : null);
        if (!foreground) prepared.SetVideoPaused(true);

        prepared.StatusChanged += msg => RunOnUiThread(() =>
        {
            if (ReferenceEquals(session, prepared) && !IsFinishing) statusText.Text = msg;
        });
        inputRouter?.Trace.Reset();
        prepared.InputsReleased += () => RunOnUiThread(() =>
        {
            if (ReferenceEquals(session, prepared) && !IsFinishing)
                inputRouter?.OnSessionInputsReleased();
        });
        prepared.FirstFramePresented += () => RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, prepared) || IsFinishing) return;
            SessionKeepAliveService.Start(this);
            ClearFrozenVideo();
            reconnecting = false;
            prepared.InputSuspended = false;
            FluentMotion.AnimateOverlayOut(connectOverlay, EnterImmersiveMode);
            FluentMotion.AnimateEntrance(sessionPill, offsetDp: -12f, durationMs: FluentMotion.NormalMs);
            secureAttentionBtn.Visibility = prepared.SupportsSecureAttention ? ViewStates.Visible : ViewStates.Gone;
            ApplyResponsiveLayout();
            uiHandler?.PostDelayed(() => CaptureDesktopThumbnail(prepared), 1500);
        });
        prepared.VideoSizeChanged += (w, h) => RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, prepared) || IsFinishing) return;
            viewport.SetVideoSize(w, h);
            UpdateVideoSurfaceLayout();
        });
        prepared.PointerUpdated += ptr => RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, prepared) || IsFinishing) return;
            cursorView.ApplyRemoteState(ptr);
            if (viewport.TrySyncRemotePointer(ptr))
            {
                if (viewport.TryNormalizedToView(viewport.CursorNormalizedX, viewport.CursorNormalizedY, out float vx, out float vy))
                    cursorView.UpdateLocalPosition(vx, vy);
            }
        });
        prepared.PointerStyleChanged += update => RunOnUiThread(() =>
        {
            if (ReferenceEquals(session, prepared) && !IsFinishing && !IsDestroyed)
                cursorView.ApplyStyle(update);
        });

        reconnecting = retrying;
        if (retrying) extraKeysBar.Visibility = ViewStates.Gone;
        UpdateReconnectScrim();
        if (connectOverlay.Visibility != ViewStates.Visible)
            FluentMotion.AnimateOverlayIn(connectOverlay, connectCard);
        EnterImmersiveMode();
        ShowConnectionProgress(true);
        sessionPill.Visibility = ViewStates.Gone;
        secureAttentionBtn.Visibility = ViewStates.Gone;
        hudText.Visibility = showHud ? ViewStates.Visible : ViewStates.Gone;
        ResetTrafficHud();
        hudText.Text = "";
        ScheduleHudTick(prepared, sampleTraffic: true);
        return prepared;
    }

    Task<RemoteDesktopSession?> ReplaceSessionAsync(RemoteDesktopSession previous, CancellationToken token)
    {
        var ready = new TaskCompletionSource<RemoteDesktopSession?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, previous) || token.IsCancellationRequested || IsFinishing || IsDestroyed)
            {
                ready.TrySetResult(null);
                return;
            }
            ResetTouchInput();
            previous.Dispose();
            ready.TrySetResult(PrepareSession(retrying: true));
        });
        return ready.Task;
    }

    void BeginSessionConnect(string ip, int port, string username, string password)
    {
        if (session is not null || IsFinishing) return;
        (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(passInput.WindowToken, HideSoftInputFlags.None);
        string displayName = string.IsNullOrWhiteSpace(pcName) ? ip : pcName;
        // An Intent/list row may predate a completed certificate confirmation.
        // Resolve trust for the actual endpoint on every attempt.
        var route = relayTarget;
        var saved = route is null ? ConnectionStore.FindDirect(this, ip, port) : ConnectionStore.FindRelay(this, route);
        var pathPreference = saved?.PathPreference ?? ConnectionPathPreference.Automatic;
        string pinToUse = route is not null
            ? route.MatchesFingerprint(saved?.Fingerprint ?? "") ? route.HostFingerprint : ""
            : saved?.Fingerprint ?? "";
        var additional = HasLanPermission() ? saved?.AdditionalEndpoints : null;
        var directEntry = saved ?? new SavedHostEntry(displayName, ip, port, pinToUse, username, DateTime.UtcNow.Ticks);
        try
        {
            if (route is null)
                ConnectionStore.SaveOrUpdate(this, directEntry with { Username = username, LastUsedUtcTicks = DateTime.UtcNow.Ticks });
            else if (saved is not null)
            {
                ConnectionStore.SaveOrUpdate(this, saved with { Username = username, LastUsedUtcTicks = DateTime.UtcNow.Ticks });
                if (saved.Username.Length > 0 && saved.Username != username)
                    PasswordStore.Clear(this, ip, port, saved.Username, route);
            }
        }
        catch (IOException)
        {
            ShowConnectionProgress(false);
            statusText.Text = AndroidStrings.Get("qr_save_failed");
            return;
        }

        var cts = new CancellationTokenSource();
        sessionCts = cts;
        var activeSession = PrepareSession();

        _ = Task.Run(async () =>
        {
            string endMessage = AndroidStrings.Get("disconnected");
            bool credentialsRejected = false;
            bool replaced = false;
            try
            {
                activeSession = await RunReconnectLoopAsync(
                    activeSession, ip, port, username, password, route, saved, directEntry,
                    pinToUse, pathPreference, additional, cts.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                (endMessage, credentialsRejected, replaced) = MapSessionError(error, cts.IsCancellationRequested);
            }
            finally
            {
                SessionKeepAliveService.Stop(this);
                password = "";
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"session_end replaced={replaced} cancelled={cts.IsCancellationRequested}");
            }

            FinishSessionOnUi(activeSession, ip, port, username, route, endMessage, credentialsRejected, replaced);
        });
    }

    async Task<RemoteDesktopSession> RunReconnectLoopAsync(
        RemoteDesktopSession activeSession,
        string ip,
        int port,
        string username,
        string password,
        DeviceRelayTarget? route,
        SavedHostEntry? saved,
        SavedHostEntry directEntry,
        string pinToUse,
        ConnectionPathPreference pathPreference,
        IReadOnlyList<ConnectionEndpoint>? additional,
        CancellationToken sessionToken)
    {
        string? approvedPin = null;
        var outage = new System.Diagnostics.Stopwatch();
        int retry = 0;
        bool recoveringDesktop = false;
        bool recoveringNetwork = false;
        bool preferRelayTcp = false;
        while (true)
        {
            bool recovering = retry > 0;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            if (recovering)
            {
                var remaining = ConnectionRecovery.RecoveryWindow - outage.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException(AndroidStrings.Get("err_reconnect_exhausted"));
                attempt.CancelAfter(remaining);
            }
            var visible = new System.Diagnostics.Stopwatch();
            activeSession.FirstFramePresented += () =>
            {
                visible.Start();
                if (recovering) attempt.CancelAfter(Timeout.InfiniteTimeSpan);
            };
            string? verified = null;
            var observedSession = activeSession;
            using var network = AndroidDefaultNetworkWatch.Start(this, () => observedSession.HasPresentedFrame,
                observedSession.NotifyNetworkChanged);
            try
            {
                await activeSession.RunAsync(ip, port, approvedPin ?? pinToUse, username, password,
                    AndroidDeviceKey.OpenProbeKey,
                    (pin, token) => recovering || route is not null && !route.MatchesFingerprint(pin)
                        ? Task.FromResult(false) : ConfirmServerCertificateAsync(pin, token),
                    pin =>
                    {
                        verified = pin;
                        if (!recovering && route is null)
                            ConnectionStore.SaveOrUpdate(this, directEntry with
                            { Fingerprint = pin, Username = username, LastUsedUtcTicks = DateTime.UtcNow.Ticks });
                        else if (!recovering && route is not null && pin != pinToUse && route.MatchesFingerprint(pin) &&
                            ConnectionStore.FindRelay(this, route) is { } verifiedRelay)
                            ConnectionStore.SaveOrUpdate(this, verifiedRelay with { Fingerprint = pin });
                    }, attempt.Token,
                    recovering ? null : ConfirmSessionTakeoverAsync,
                    recovering ? null : ConfirmRdpTakeoverAsync, reconnectOnly: recovering, relayTarget: route,
                    preferTcp: preferRelayTcp, videoTransport: videoTransport, stunHost: relayStunHost, requestTotp: RequestTotpAsync,
                    additionalDirectEndpoints: preferRelayTcp && pathPreference != ConnectionPathPreference.DirectOnly ? null : additional,
                    directPathCache: network is not null && (!preferRelayTcp || pathPreference == ConnectionPathPreference.DirectOnly) && HasLanPermission()
                        ? AndroidDefaultNetworkWatch.DirectPaths : null,
                    deviceProfileId: saved?.Id ?? Guid.Empty, pathPreference: pathPreference,
                    requiredDirectEndpoint: saved?.RequiredDirectEndpoint,
                    directoryAliases: route == saved?.Relay ? saved?.AdditionalDirectoryAliases : null,
                    allowLocalCandidates: HasLanPermission()).ConfigureAwait(false);
                return activeSession;
            }
            catch (Exception error) when (!sessionToken.IsCancellationRequested)
            {
                if (activeSession.HasPresentedFrame)
                {
                    approvedPin = verified ?? approvedPin;
                    if (visible.Elapsed >= TimeSpan.FromSeconds(10))
                    {
                        retry = 0;
                        outage.Reset();
                        recoveringDesktop = false;
                        recoveringNetwork = false;
                    }
                }
                var transportRecovery = ConnectionRecovery.EvaluateTransportFailure(error, approvedPin is not null,
                    activeSession.RequiresTcpRecovery, recoveringNetwork, activeSession.NetworkChangePending, route is not null);
                recoveringNetwork = transportRecovery.RecoveringNetwork;
                preferRelayTcp |= videoTransport == NetworkMode.Auto && transportRecovery.ForceTcp;
                bool retryDesktop = ConnectionRecovery.CanRetryDesktop(error, recoveringDesktop);
                if (approvedPin is null || !(retryDesktop || transportRecovery.Retry)) throw;
                if (!outage.IsRunning) outage.Start();
                recoveringDesktop |= retryDesktop;
                var delay = ConnectionRecovery.Delay(++retry, outage.Elapsed, Random.Shared.NextDouble());
                if (delay is null) throw new TimeoutException(AndroidStrings.Get("err_reconnect_exhausted"), error);
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"reconnect_wait attempt={retry} desktop={recoveringDesktop} cause={error.GetType().Name} delay_ms={(int)delay.Value.TotalMilliseconds}");
                var replacement = await ReplaceSessionAsync(activeSession, sessionToken).ConfigureAwait(false);
                if (replacement is null) return activeSession;
                activeSession = replacement;
                RunOnUiThread(() =>
                {
                    if (!IsFinishing && !IsDestroyed) statusText.Text = AndroidStrings.Get("status_reconnecting");
                });
                bool networkAvailable = false;
                if (recoveringNetwork && network is not null)
                    networkAvailable = await network.WaitForNewDefaultNetwork(delay.Value, sessionToken).ConfigureAwait(false);
                else
                    await Task.Delay(delay.Value, sessionToken).ConfigureAwait(false);
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"reconnect_resume attempt={retry} trigger={(networkAvailable ? "default-network" : "backoff")}");
            }
        }
    }

    static (string Message, bool CredentialsRejected, bool Replaced) MapSessionError(Exception error, bool cancelled) => error switch
    {
        System.OperationCanceledException when cancelled => (AndroidStrings.Get("disconnected"), false, false),
        GuestSignalingException => (AndroidStrings.Get("Devices.GuestSignalingFailed"), false, false),
        RequiredConnectionPathUnavailableException => (AndroidStrings.Get("Devices.RequiredPathUnavailable"), false, false),
        HostConsentRejectedException => (AndroidStrings.Get("err_host_rejected"), false, false),
        PasswordLoginRejectedException => (AndroidStrings.Get("err_invalid_credentials"), true, false),
        HostAdmissionException ex => (ex.Reason switch
        {
            "admission-pending-v5" => AndroidStrings.Get("err_admission_pending"),
            "admission-busy-v5" => AndroidStrings.Get("err_admission_busy"),
            "admission-rate-limited-v5" => AndroidStrings.Get("err_admission_rate_limited"),
            "takeover-cancel-v5" => AndroidStrings.Get("err_takeover_cancelled"),
            TotpExchange.Cancelled => RelaxDesk.Core.Localization.Strings.Get("Admission.Cancelled"),
            TotpExchange.Rejected => RelaxDesk.Core.Localization.Strings.Get("Admission.TotpRejected"),
            FullControlProtocol.UpdateRequired => RelaxDesk.Core.Localization.Strings.Get("Admission.UpdateRequired"),
            VideoSettingsProtocol.PolicyUnavailableKind => RelaxDesk.Core.Localization.Strings.Get("Admission.VideoPolicyUnavailable"),
            "admission-rdp-taken-over-v1" => AndroidStrings.Get("err_rdp_took_over"),
            "admission-rdp-takeover-failed-v1" => AndroidStrings.Get("err_rdp_takeover_failed"),
            _ => AndroidStrings.Get("err_session_state_changed")
        }, false, false),
        RemoteSessionEndedException ex => (AndroidStrings.Get(ex.Reason switch
        {
            SessionEndReason.ReplacedByViewer => "err_session_replaced",
            SessionEndReason.ExternalRdpTookOver => "err_rdp_took_over",
            SessionEndReason.MaximumDuration => "err_session_maximum_duration",
            SessionEndReason.InputIdleTimeout => "err_session_input_idle_timeout",
            _ => "err_session_ended"
        }), false, ex.Reason == SessionEndReason.ReplacedByViewer),
        UdpMediaUnavailableException => (AndroidStrings.Get("video_transport_unavailable"), false, false),
        AuthenticationException => (AndroidStrings.Get("err_tls_auth_failed"), false, false),
        _ => ($"{error.GetType().Name}: {error.Message}", false, false)
    };

    void FinishSessionOnUi(
        RemoteDesktopSession activeSession,
        string ip,
        int port,
        string username,
        DeviceRelayTarget? route,
        string endMessage,
        bool credentialsRejected,
        bool replaced)
    {
        RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, activeSession)) return;
            ResetTouchInput();
            ClearFrozenVideo();
            reconnecting = false;
            activeSession.Dispose();
            session = null;
            sessionCts?.Dispose();
            sessionCts = null;
            if (IsFinishing || IsDestroyed) return;
            if (replaced)
            {
                Toast.MakeText(this, endMessage, ToastLength.Short)?.Show();
                Finish();
                return;
            }
            DismissUploadBanner(immediate: true);
            sessionPill.Visibility = ViewStates.Gone;
            extraKeysBar.Visibility = ViewStates.Gone;
            hudText.Visibility = ViewStates.Gone;
            FluentMotion.AnimateOverlayIn(connectOverlay, connectCard);
            EnterImmersiveMode();
            ShowConnectionProgress(false);
            if (credentialsRejected)
            {
                PasswordStore.Clear(this, ip, port, username, route);
                passInput.Text = "";
                if (foreground) passInput.RequestFocus();
            }
            else if (foreground)
            {
                LoadSavedPasswordIfAny();
            }
            statusText.Text = endMessage;
        });
    }

    Task<bool> ConfirmSessionTakeoverAsync(CancellationToken ct) => ConnectionConfirmation.Show(this,
        AndroidStrings.Get("takeover_title"),
        AndroidStrings.Get("takeover_msg"),
        AndroidStrings.Get("takeover_accept"), ct);

    Task<bool> ConfirmRdpTakeoverAsync(CancellationToken ct) => ConnectionConfirmation.Show(this,
        AndroidStrings.Get("takeover_title"),
        AndroidStrings.Get("rdp_takeover_msg"),
        AndroidStrings.Get("takeover_accept"), ct);

    Task<bool> ConfirmServerCertificateAsync(string fingerprint, CancellationToken ct) =>
        ConnectionConfirmation.VerifyHost(this, fingerprint, ct);

    async Task<TotpAnswer?> RequestTotpAsync(CancellationToken ct)
    {
        var completion = new TaskCompletionSource<TotpAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        AlertDialog? dialog = null;
        using var registration = ct.Register(() =>
        {
            completion.TrySetCanceled(ct);
            RunOnUiThread(() => dialog?.Dismiss());
        });
        RunOnUiThread(() =>
        {
            if (ct.IsCancellationRequested || IsDestroyed || IsFinishing)
            {
                completion.TrySetResult(null);
                return;
            }
            var builder = AndroidTheme.CreateDialogBuilder(this);
            ClearFrozenVideo();
            var context = builder.Context!;
            var palette = AndroidTheme.GetPalette(this);
            var panel = new LinearLayout(context) { Orientation = Orientation.Vertical };
            panel.SetPadding(Dp(20), 0, Dp(20), Dp(8));
            var input = new EditText(context);
            input.SetSingleLine(true);
            input.InputType = global::Android.Text.InputTypes.ClassNumber;
            AndroidTheme.StyleField(input, palette);
            panel.AddView(input);
            var remember = new CheckBox(context) { Text = RelaxDesk.Core.Localization.Strings.Get("Admission.RememberDevice") };
            remember.SetTextColor(palette.PrimaryText);
            panel.AddView(remember);
            dialog = builder
                .SetTitle(RelaxDesk.Core.Localization.Strings.Get("Admission.Authentication"))!
                .SetMessage(RelaxDesk.Core.Localization.Strings.Get("Admission.EnterTotp"))!
                .SetView(panel)!
                .SetCancelable(false)!
                .SetPositiveButton(RelaxDesk.Core.Localization.Strings.Get("Admission.Continue"), (_, _) =>
                {
                    string code = input.Text?.Trim() ?? "";
                    completion.TrySetResult(TotpExchange.IsCode(code) ? new(code, remember.Checked) : null);
                })!
                .SetNegativeButton(AndroidStrings.Get("cancel"), (_, _) => completion.TrySetResult(null))!
                .Show();
        });
        return await completion.Task;
    }
}
