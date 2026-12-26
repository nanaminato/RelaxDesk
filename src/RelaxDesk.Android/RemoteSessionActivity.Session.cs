using RelaxDesk.Mobile.Media;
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

    internal void BindSession(RemoteDesktopSession prepared, bool retrying)
    {
        if (session == prepared || IsDestroyed || IsFinishing) return;
        UnbindSession();
        HideKeyboard();
        sessionMenu?.Dismiss();
        session = prepared;
        viewport.ResetPointer();
        cursorView.ApplyStyle(new(RemoteCursorMode.Default));
        prepared.AttachSurface(foreground ? activeSurface : null);
        prepared.SetVideoPaused(!foreground);
        audioMuted = prepared.AudioMuted;
        prepared.CaptureBeforeRetry = () => FreezeVideoAsync(prepared);

        prepared.StatusChanged += OnStatusChanged;
        void OnStatusChanged(string msg) => RunOnUiThread(() =>
        {
            if (ReferenceEquals(session, prepared) && !IsFinishing) statusText.Text = msg;
        });
        inputRouter?.Trace.Reset();
        prepared.InputsReleased += OnInputsReleased;
        void OnInputsReleased() => RunOnUiThread(() =>
        {
            if (ReferenceEquals(session, prepared) && !IsFinishing)
                inputRouter?.OnSessionInputsReleased();
        });
        prepared.Established += OnEstablished;
        void OnEstablished() => RunOnUiThread(() =>
        {
            if (ReferenceEquals(session, prepared) && !IsFinishing && inputRouter is not null)
                inputRouter.SupportsHostTextInjectionPolicy = prepared.SupportsTextInjectionPolicy;
        });
        var notices = new TextInjectionNotices(prepared.LastTextSequence);
        Toast? textToast = null;
        bool bound = true;
        prepared.TextInjectionStatusReceived += OnTextInjectionStatus;
        void OnTextInjectionStatus(long sequence, string status, CancellationToken token) => RunOnUiThread(() =>
        {
            if (!bound || token.IsCancellationRequested || !ReferenceEquals(session, prepared) ||
                !foreground || IsFinishing || IsDestroyed || !notices.Accept(sequence, prepared.LastTextSequence, status, System.Environment.TickCount64))
                return;
            string? key = status switch
            {
                TextInjectionProtocol.StatusUnicodeFallback => "text_injection_status_unicode_fallback",
                TextInjectionProtocol.StatusUnavailable => "text_injection_status_unavailable",
                TextInjectionProtocol.StatusPartial => "text_injection_status_partial",
                TextInjectionProtocol.StatusRejected => "text_injection_status_rejected",
                TextInjectionProtocol.StatusUnknown => "text_injection_status_unknown",
                _ => null
            };
            textToast?.Cancel();
            textToast = key == null ? null : Toast.MakeText(this, AndroidStrings.Get(key), ToastLength.Short);
            textToast?.Show();
        });
        prepared.FirstFramePresented += OnFirstFramePresented;
        void OnFirstFramePresented() => RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, prepared) || IsFinishing) return;

            ClearFrozenVideo();
            reconnecting = false;
            prepared.InputSuspended = !foreground;
            FluentMotion.AnimateOverlayOut(connectOverlay, EnterImmersiveMode);
            FluentMotion.AnimateEntrance(sessionPill, offsetDp: -12f, durationMs: FluentMotion.NormalMs);
            secureAttentionBtn.Visibility = prepared.SupportsSecureAttention ? ViewStates.Visible : ViewStates.Gone;
            ApplyResponsiveLayout();
            uiHandler?.PostDelayed(() => CaptureDesktopThumbnail(prepared), 1500);
        });
        prepared.VideoSizeChanged += OnVideoSizeChanged;
        void OnVideoSizeChanged(int w, int h) => RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, prepared) || IsFinishing) return;
            viewport.SetVideoSize(w, h);
            UpdateVideoSurfaceLayout();
        });
        prepared.PointerUpdated += OnPointerUpdated;
        void OnPointerUpdated(RemotePointerState ptr) => RunOnUiThread(() =>
        {
            if (!ReferenceEquals(session, prepared) || IsFinishing) return;
            cursorView.ApplyRemoteState(ptr);
            if (viewport.TrySyncRemotePointer(ptr))
            {
                if (viewport.TryNormalizedToView(viewport.CursorNormalizedX, viewport.CursorNormalizedY, out float vx, out float vy))
                    cursorView.UpdateLocalPosition(vx, vy);
            }
        });
        prepared.PointerStyleChanged += OnPointerStyleChanged;
        void OnPointerStyleChanged(RemotePointerUpdate update) => RunOnUiThread(() =>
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
        unsubscribe = () =>
        {
            prepared.InputsReleased -= OnInputsReleased;
            prepared.Established -= OnEstablished;
            bound = false;
            textToast?.Cancel();
            prepared.TextInjectionStatusReceived -= OnTextInjectionStatus;
            prepared.FirstFramePresented -= OnFirstFramePresented;
            prepared.VideoSizeChanged -= OnVideoSizeChanged;
            prepared.StatusChanged -= OnStatusChanged;
            prepared.PointerUpdated -= OnPointerUpdated;
            prepared.PointerStyleChanged -= OnPointerStyleChanged;
            prepared.CaptureBeforeRetry = null;
        };
        if (prepared.Connected && inputRouter is not null)
            inputRouter.SupportsHostTextInjectionPolicy = prepared.SupportsTextInjectionPolicy;
        if (prepared.VideoSize is { Width: > 0 } size) OnVideoSizeChanged(size.Width, size.Height);
        if (prepared.HasPresentedFrame) OnFirstFramePresented();
        else if (retrying) statusText.Text = AndroidStrings.Get("status_reconnecting");
    }

    Action? unsubscribe;
    internal void UnbindSession()
    {
        clipboardDialog++;
        inputRouter?.ReleaseAll("session_detached");
        ResetTouchInput();
        unsubscribe?.Invoke();
        unsubscribe = null;
        session = null;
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

        var owner = RemoteSessionManager.Acquire(this, ip, port, username);
        if (!owner.Matches(ip, port, username, route))
        {
            ShowConnectionProgress(false);
            statusText.Text = AndroidStrings.Get("session_busy");
            return;
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != Permission.Granted &&
            !ShouldShowRequestPermissionRationale("android.permission.POST_NOTIFICATIONS"))
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 33);
        owner.Attach(this);
        owner.Connect(ip, port, username, password, route, saved, directEntry, pinToUse, pathPreference, additional);
    }

    internal static (string Message, bool CredentialsRejected, bool Replaced) MapSessionError(Exception error, bool cancelled) => error switch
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

    internal void FinishSessionOnUi(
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
            UnbindSession();
            manager = null;
            if (IsFinishing || IsDestroyed) return;
            if (replaced)
            {
                Toast.MakeText(this, endMessage, ToastLength.Short)?.Show();
                Finish();
                return;
            }
            DismissTransferBanner(immediate: true);
            sessionPill.Visibility = ViewStates.Gone;
            extraKeysBar.Visibility = ViewStates.Gone;
            hudText.Visibility = ViewStates.Gone;
            FluentMotion.AnimateOverlayIn(connectOverlay, connectCard);
            EnterImmersiveMode();
            ShowConnectionProgress(false);
            if (credentialsRejected)
            {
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

    internal Task<bool> ConfirmSessionTakeoverAsync(CancellationToken ct) => ConnectionConfirmation.Show(this,
        AndroidStrings.Get("takeover_title"),
        AndroidStrings.Get("takeover_msg"),
        AndroidStrings.Get("takeover_accept"), ct);

    internal Task<bool> ConfirmRdpTakeoverAsync(CancellationToken ct) => ConnectionConfirmation.Show(this,
        AndroidStrings.Get("takeover_title"),
        AndroidStrings.Get("rdp_takeover_msg"),
        AndroidStrings.Get("takeover_accept"), ct);

    internal Task<bool> ConfirmServerCertificateAsync(string fingerprint, CancellationToken ct) =>
        ConnectionConfirmation.VerifyHost(this, fingerprint, ct);

    internal async Task<TotpAnswer?> RequestTotpAsync(CancellationToken ct)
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
