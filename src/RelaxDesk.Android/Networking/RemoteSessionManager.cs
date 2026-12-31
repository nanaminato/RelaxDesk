using Android.Content;
using Android.Content.PM;
using Android.OS;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Mobile.Media;

namespace RelaxDesk.Mobile;

// UI attachment, replacement and final release are serialized on the main looper.
internal sealed class RemoteSessionManager
{
    static readonly SessionSlot<RemoteSessionManager> slot = new();
    public static RemoteSessionManager? Current => slot.Current;
    public static RemoteSessionManager Acquire(RemoteSessionActivity view, string ip, int port, string user) =>
        slot.Acquire(() => new(view, ip, port, user));

    readonly Context context;
    readonly Handler main = new(Looper.MainLooper!);
    readonly SessionLifetime lifetime = new();
    readonly string host, user;
    readonly int port;
    readonly Guid deviceId;
    readonly AndroidPictureMode pictureMode;
    readonly VideoProfile videoProfile;
    readonly DeviceRelayTarget? relay;
    readonly NetworkMode videoTransport;
    readonly string? relayStunHost;
    readonly Intent launch;
    volatile RemoteSessionActivity? view;
    RemoteDesktopSession? active;
    bool started, transfersOnly;
    volatile string? verifiedHost;
    public SessionTransfers? Transfers => active?.Transfers;
    public string? HostIdentity => active?.Transfers?.Host ?? verifiedHost;
    public TransferJob[] Pending => AndroidUploadSources.Jobs.Snapshot()
        .Where(j => j.Host == HostIdentity && j.Pending && j.State != TransferState.Cancelling).ToArray();

    public string? EndMessage { get; private set; }

    string? serviceFailure;
    public void ServiceFailed()
    {
        serviceFailure = AndroidStrings.Get("service_failed");
        Stop();
    }

    public void ServiceTimedOut()
    {
        serviceFailure = AndroidStrings.Get("tasks_timeout");
        string? identity = HostIdentity;
        Stop();
        _ = Task.Run(() =>
        {
            try
            {
                var jobs = AndroidUploadSources.Jobs;
                foreach (var job in jobs.Snapshot().Where(j => j.Host == identity && j.Pending))
                    jobs.Pause(job.Id, "timeout");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // Startup also converts unfinished jobs into a safe pause.
        });
    }

    public void ContinueTransfers()
    {
        transfersOnly = true;
        void Check()
        {
            if (!transfersOnly || Current != this) return;
            if (Pending.Length == 0) Stop();
            else main.PostDelayed(Check, 750);
        }
        main.PostDelayed(Check, 750);
    }
    public Guid SessionId => lifetime.SessionId;
    public Intent Launch => new(launch);
    RemoteSessionActivity? View => view is { VisibleForPrompt: true } target ? target : null;

    RemoteSessionManager(RemoteSessionActivity activity, string ip, int port, string user)
    {
        context = activity.ApplicationContext!;
        (host, this.port, this.user) = (ip, port, user);
        (deviceId, pictureMode, videoProfile, relay, videoTransport, relayStunHost) = activity.SessionOptions;
        launch = new Intent(activity.Intent);
        launch.SetClass(context, typeof(RemoteSessionActivity));
        launch.PutExtra(RemoteSessionActivity.ExtraHost, host);
        launch.PutExtra(RemoteSessionActivity.ExtraPort, port);
        launch.PutExtra(RemoteSessionActivity.ExtraUser, user);
        launch.PutExtra("rd_session", SessionId.ToString());
        launch.SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
    }

    public bool Matches(string ip, int number, string name, DeviceRelayTarget? route) =>
        host.Equals(ip, StringComparison.OrdinalIgnoreCase) && port == number && user == name && relay == route;

    bool HasLanPermission() => !OperatingSystem.IsAndroidVersionAtLeast(37) ||
        context.CheckSelfPermission("android.permission.ACCESS_LOCAL_NETWORK") == Permission.Granted;

    public void Attach(RemoteSessionActivity target)
    {
        if (view != target && view is { } old) Detach(old);
        transfersOnly = false;
        view = target;
        target.manager = this;
        target.Intent?.PutExtra("rd_session", SessionId.ToString());
        if (active is not null) target.BindSession(active, lifetime.Generation > 1);
    }

    public void Detach(RemoteSessionActivity target)
    {
        if (view != target) return;
        target.UnbindSession();
        view = null;
        if (active is null) return;
        active.ReleaseAllInputs();
        active.InputSuspended = true;
        active.SetVideoPaused(true);
        active.AttachSurface(null);
    }

    public void Stop() { if (Current == this) lifetime.Stop(); }

    RemoteDesktopSession PrepareSession(bool muted = false)
    {
        long generation = lifetime.Advance();
        var thumbnailMode = DeviceThumbnailStore.GetMode(context);
        var targetDeviceId = deviceId;
        var prepared = new RemoteDesktopSession
        {
            HdrDisplay = () => view?.Window?.DecorView?.Display,
            ForceSdr = AndroidConnectionPreferences.ReadForceSdr(context),
            PictureMode = pictureMode,
            AudioQuality = AudioQualityPreference.Read(context),
            VideoProfile = videoProfile,
            NetworkRecommendations = AndroidConnectionPreferences.RecommendationsEnabled(context),
            RequestWallpaperThumbnail = targetDeviceId != Guid.Empty && thumbnailMode == ThumbnailSourceMode.Wallpaper,
            KnownWallpaperSha256 = targetDeviceId != Guid.Empty && thumbnailMode == ThumbnailSourceMode.Wallpaper
                ? DeviceThumbnailStore.ReadWallpaperHash(context, targetDeviceId)
                : null
        };
        if (targetDeviceId != Guid.Empty && context is { } appContext)
        {
            prepared.WallpaperThumbnailReceived += (jpeg, sha256) =>
            {
                if (DeviceThumbnailStore.GetMode(appContext) == ThumbnailSourceMode.Wallpaper)
                    _ = Task.Run(() => DeviceThumbnailStore.SaveJpeg(appContext, targetDeviceId, jpeg, sha256));
            };
        }
        prepared.InputSuspended = true;
        prepared.ConfigureVideo(AndroidConnectionPreferences.ReadVideoPreferences(context));
        prepared.SetVideoPaused(view is null);
        prepared.SetAudioMuted(muted);
        active = prepared;
        view?.BindSession(prepared, generation > 1);
        if (DiagnosticLogPreference.Enabled)
            global::Android.Util.Log.Info("RelaxDesk", $"connection_generation={generation} reconnects={generation - 1}");
        return prepared;
    }

    Task<RemoteDesktopSession> ReplaceAsync(RemoteDesktopSession previous, CancellationToken token)
    {
        var ready = new TaskCompletionSource<RemoteDesktopSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Post(() =>
        {
            if (previous != active || token.IsCancellationRequested) { ready.TrySetCanceled(token); return; }
            try
            {
                bool muted = previous.AudioMuted;
                view?.UnbindSession();
                previous.Dispose();
                var next = PrepareSession(muted);
                ready.TrySetResult(next);
            }
            catch (Exception error) { ready.TrySetException(error); }
        });
        return ready.Task;
    }

    public void Connect(string ip, int port, string username, string password, DeviceRelayTarget? route,
        SavedHostEntry? saved, SavedHostEntry directEntry, string pinToUse, ConnectionPathPreference pathPreference,
        IReadOnlyList<ConnectionEndpoint>? additional)
    {
        if (started) return;
        started = true;
        var initial = PrepareSession();
        if (!SessionKeepAliveService.Start(context, SessionId))
        {
            Finish(AndroidStrings.Get("service_failed"), false, false);
            return;
        }
        _ = Task.Run(async () =>
        {
            string message = AndroidStrings.Get("disconnected");
            bool rejected = false, replaced = false;
            try
            {
                await RunReconnectLoopAsync(initial, ip, port, username, password, route, saved, directEntry,
                    pinToUse, pathPreference, additional, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                (message, rejected, replaced) = RemoteSessionActivity.MapSessionError(error, lifetime.Token.IsCancellationRequested);
            }
            finally
            {
                password = "";
                main.Post(() => Finish(message, rejected, replaced));
            }
        });
    }

    void Finish(string message, bool rejected, bool replaced)
    {
        if (!slot.Release(this)) return;
        message = serviceFailure ?? message;
        EndMessage = message;
        SessionKeepAliveService.Stop(context);
        if (rejected) PasswordStore.Clear(context, host, port, user, relay);
        view?.FinishSessionOnUi(active!, host, port, user, relay, message, rejected, replaced);
        view = null;
        active?.Dispose();
        lifetime.Dispose();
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
        Guid? signIn = null;
        ConnectionEndpoint? signInPeer = null;
        DeviceRelayTarget? signInRoute = null;
        int pendingAdmissions = 0;
        while (true)
        {
            bool recovering = retry > 0;
            using var attempt = lifetime.Attempt();
            if (recovering)
            {
                var remaining = ConnectionRecovery.RecoveryWindow - outage.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new ReconnectExhaustedException();
                attempt.CancelAfter(remaining);
            }
            var visible = new System.Diagnostics.Stopwatch();
            activeSession.Established += () =>
            {
                verifiedHost = activeSession.Transfers?.Host ?? verifiedHost;
                visible.Start();
                if (recovering) attempt.CancelAfter(Timeout.InfiniteTimeSpan);
            };
            string? verified = null;
            var observedSession = activeSession;
            long generation = lifetime.Generation;
            using var network = AndroidDefaultNetworkWatch.Start(context,
                () => lifetime.Current(generation) && observedSession.Connected,
                () => { if (lifetime.Current(generation)) observedSession.NotifyNetworkChanged(); });
            try
            {
                activeSession.ResumeSignInGrant = signIn;
                var attemptRoute = signIn.HasValue ? signInRoute : route;
                bool allowLocal = HasLanPermission();
                await activeSession.RunAsync(ip, port, approvedPin ?? pinToUse, username, password,
                    AndroidDeviceKey.OpenProbeKey,
                    (pin, token) => recovering || route is not null && !route.MatchesFingerprint(pin)
                        ? Task.FromResult(false) : View?.ConfirmServerCertificateAsync(pin, token) ?? Task.FromResult(false),
                    pin =>
                    {
                        verified = pin;
                        verifiedHost ??= pin;
                        if (!recovering && route is null)
                            ConnectionStore.SaveOrUpdate(context, directEntry with
                            { Fingerprint = pin, Username = username, LastUsedUtcTicks = DateTime.UtcNow.Ticks });
                        else if (!recovering && route is not null && pin != pinToUse && route.MatchesFingerprint(pin) &&
                            ConnectionStore.FindRelay(context, route) is { } verifiedRelay)
                            ConnectionStore.SaveOrUpdate(context, verifiedRelay with { Fingerprint = pin });
                    }, attempt.Token,
                    recovering ? null : ct => View?.ConfirmSessionTakeoverAsync(ct) ?? Task.FromResult(false),
                    recovering ? null : ct => View?.ConfirmRdpTakeoverAsync(ct) ?? Task.FromResult(false), reconnectOnly: recovering, relayTarget: attemptRoute,
                    preferTcp: preferRelayTcp, videoTransport: videoTransport, stunHost: relayStunHost, requestTotp: ct => View?.RequestTotpAsync(ct) ?? Task.FromResult<TotpAnswer?>(null),
                    additionalDirectEndpoints: signIn.HasValue || !allowLocal ? null : additional,
                    directPathCache: network is not null && allowLocal && !signIn.HasValue
                        ? AndroidDefaultNetworkWatch.DirectPaths : null,
                    addressPreference: saved?.AddressPreference ?? directEntry.AddressPreference,
                    deviceProfileId: saved?.Id ?? Guid.Empty,
                    pathPreference: !signIn.HasValue ? pathPreference : signInRoute is null
                        ? ConnectionPathPreference.SpecifiedDirect : ConnectionPathPreference.RelayOnly,
                    requiredDirectEndpoint: signIn.HasValue ? signInPeer : saved?.RequiredDirectEndpoint,
                    directoryAliases: !signIn.HasValue && route == saved?.Relay ? saved?.AdditionalDirectoryAliases : null,
                    allowLocalCandidates: allowLocal).ConfigureAwait(false);
                return activeSession;
            }
            catch (Exception error) when (!sessionToken.IsCancellationRequested)
            {
                if (activeSession.Connected)
                {
                    if (activeSession.EndAfterSignIn) return activeSession;
                    approvedPin = verified ?? approvedPin;
                    signIn = activeSession.SignInGrant;
                    signInPeer = activeSession.SignInEndpoint;
                    signInRoute = activeSession.SignInRelay;
                    if (signIn.HasValue && !ConnectionRecovery.IsTransient(error)) throw;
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
                if (approvedPin is null || !(signIn.HasValue ? ConnectionRecovery.CanRetrySignIn(error)
                    : retryDesktop || transportRecovery.Retry)) throw;
                if (!outage.IsRunning) outage.Start();
                recoveringDesktop |= retryDesktop;
                retry++;
                if (signIn.HasValue && error is HostAdmissionException) pendingAdmissions++;
                var delay = signIn.HasValue ? ConnectionRecovery.SignInDelay(retry, outage.Elapsed, pendingAdmissions)
                    : ConnectionRecovery.Delay(retry, outage.Elapsed, Random.Shared.NextDouble());
                if (delay is null) throw new ReconnectExhaustedException(error);
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"reconnect_wait attempt={retry} desktop={recoveringDesktop} cause={error.GetType().Name} delay_ms={(int)delay.Value.TotalMilliseconds}");
                activeSession = await ReplaceAsync(activeSession, sessionToken).ConfigureAwait(false);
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

}
