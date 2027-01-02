using Avalonia.Controls;
using Avalonia.VisualTree;
using RelaxDesk.Windows.Connection;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Core.Localization;
using RelaxDesk.Windows.Verification;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Avalonia.Controls.ApplicationLifetimes;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private InputMarkerProbe? _inputMarkerProbe;

    internal static SessionWindow SignInContract(IClassicDesktopStyleApplicationLifetime app, bool inputMarker)
    {
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Handoff-");
        var library = new DesktopLibrary(root.FullName);
        var window = new SessionWindow(null, library);
        window._connect.IsEnabled = false;
        if (inputMarker)
            window._inputMarkerProbe = new("avalonia", () =>
            {
                window.Activate();
                window._video.Surface.FocusInput();
                return window._video.Surface.Handle;
            });
        var main = window;
        main.Opened += async (_, _) =>
        {
            int result = 1;
            Task? running = null;
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var endpoint = ConnectionHistory.Endpoint("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
                using var cert = SessionCertificate.Create();
                string pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
                const string user = "fixture";
                string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                if (!inputMarker)
                {
                    library.Logging.SetLevel(Windows.Diagnostics.DiagnosticLogLevel.Detailed);
                    library.SetWallpapers(true);
                    window.RefreshDevices();
                }
                var record = inputMarker ? library.Remember(endpoint, user, pin, null) :
                    library.SaveProfile(null, new SavedComputer(Guid.NewGuid(), "Fixture", endpoint, null, user,
                        ViewerPreferences.OfficeDefaults, null, false, DateTimeOffset.UtcNow));
                if (inputMarker) library.SetPassword(record, password);
                else
                {
                    library.StagePassword(record, password);
                    if (library.ReadPassword(record, record, user) is not null ||
                        new DesktopLibrary(root.FullName).HasPassword(record) ||
                        root.GetFiles("devices.json*").Any(file => File.ReadAllText(file.FullName).Contains(password)))
                        throw new IOException("Unverified password persisted");
                }
                window.SelectDevice(library.Load().Single());
                window._network.SelectedIndex = 1;
                using var identity = new DesktopIdentity(record, true);
                using var key = identity.Open();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var ct = timeout.Token;
                long loginGeneration = 0;
                bool secureAttention = false;
                bool desktopReconnect = false, zoomChanged = false, zoomRestored = false;
                Action? beforeDisconnect = null;
                StatisticsWindow? verifiedStatistics = null;
                var fixture = new SignInHost(listener, cert, key, user, password, () =>
                {
                    if (window._toolbarActive && (!window._reconnect.IsOpen || window._chrome.IsEnabled ||
                        (window._still is not null) != desktopReconnect || window._current?.InputBlockedForReconnect != true))
                        throw new IOException($"Incorrect recovery cover: open={window._reconnect.IsOpen} still={window._still is not null} desktop={desktopReconnect}");
                    if (window._video.Surface.Generation == loginGeneration)
                        throw new IOException("Sign-in native child reused");
                    if (window._current?.InputReady == true || window._current?.Submitted != 0)
                        throw new IOException("Retained sign-in presentation or input");
                }, async (login, move) =>
                {
                    var attempt = window._current ?? throw new IOException("Missing desktop");
                    // The renderer queues display-ready before it posts Ready to the UI dispatcher.
                    if (attempt.InputBlockedForReconnect)
                    {
                        if (!window._reconnect.IsOpen || attempt.InputReady || attempt.TryInput(move))
                            throw new IOException("Input escaped while the reconnect cover was visible");
                        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { },
                            Avalonia.Threading.DispatcherPriority.Background, ct);
                    }
                    if (window._reconnect.IsOpen || window._still is not null || !window._chrome.IsEnabled)
                        throw new IOException("Reconnect overlay survived presentation");
                    if ((attempt.Files is null) != login || !attempt.InputReady || !attempt.TryInput(move))
                        throw new IOException($"Incorrect permissions or stale input: login={login} files={attempt.Files is not null} ready={attempt.InputReady}");
                    if (login || desktopReconnect && loginGeneration == 0) loginGeneration = window._video.Surface.Generation;
                    else if (loginGeneration == 0 || loginGeneration == window._video.Surface.Generation) throw new IOException("Missing sign-in desktop");
                    if (!inputMarker && !zoomChanged)
                    {
                        if (!window._toolbarActive || window._video.Surface.Handle == 0 ||
                            window.GetVisualDescendants().OfType<ProgressBar>().Any(bar => bar.IsEffectivelyVisible))
                            throw new IOException("Login card did not transition to the authorized desktop");
                        window._customZoom.Text = "137";
                        window._applyZoom.RaiseEvent(new(Button.ClickEvent));
                        if (library.Load().Single().Preferences.Zoom != 137 || window._view.Zoom != 137)
                            throw new IOException("Live zoom was not saved");
                        zoomChanged = true;
                        attempt.Microphone.Select("synthetic-input");
                        attempt.Microphone.Adjust(.25, true);
                        window._saveMic?.Invoke();
                        if (library.Load().Single().Preferences is not
                            { MicrophoneGain: .25, MicrophoneMuted: true, MicrophoneDeviceId: "synthetic-input" })
                            throw new IOException("Microphone preferences were not saved");
                        window._showHud.IsChecked = true;
                        if (!window._showHud.IsEnabled || !window._hud.IsVisible || window._chrome.Height != 82 ||
                            window._hud.Text?.Contains("RTT") != true)
                            throw new IOException("Missing toolbar statistics");
                        window._statistics.RaiseEvent(new(Button.ClickEvent));
                        verifiedStatistics = window._statisticsWindow ?? throw new IOException("Missing statistics");
                        window._statistics.RaiseEvent(new(Button.ClickEvent));
                        if (verifiedStatistics != window._statisticsWindow || verifiedStatistics.Owner != window)
                            throw new IOException("Duplicate or unowned statistics window");
                        await verifiedStatistics.Verify(root.FullName, endpoint.Address, password, pin, ct);
                        for (int i = 0; i <= 12; i++)
                            attempt.ObserveRefresh(new(i, 240, i * 30, i * 100_000, 0, 99));
                        window.UpdateRefreshOffer(attempt);
                        if (window._refreshPopup.IsOpen || attempt.RefreshOffer.HasValue)
                            throw new IOException("Deflate session received a GOP recommendation");
                        // Exercise the native overlay independently of the fixture's lossless stream.
                        window.ShowRefreshOffer(attempt, Core.Media.NetworkRefresh.Weak);
                        if (!window._refreshPopup.IsOpen || window._refreshPopup.Child is not Border { Child: DockPanel suggestion } ||
                            suggestion.Children[0] is not Button dismiss || suggestion.Children[1] is not Button apply ||
                            suggestion.Children[2] is not TextBlock { Text: { } text } || text != Strings.Get("Viewer.RefreshWeak"))
                            throw new IOException("Missing network refresh suggestion");
                        var before = attempt.CurrentQuality;
                        dismiss.RaiseEvent(new(Button.ClickEvent));
                        apply.RaiseEvent(new(Button.ClickEvent));
                        if (window._refreshPopup.IsOpen || attempt.RefreshOffer.HasValue || attempt.CurrentQuality != before || !attempt.QualityReady)
                            throw new IOException("Dismissed suggestion changed video settings");
                        Console.WriteLine("PASS lossless stream exclusion, simulated refresh popup, dismissal and stale apply");
                        window._refreshQuality?.Invoke();
                        if (!window._qualityButton.IsEnabled || window._qualityMenu.Items[0] is not MenuItem fps ||
                            fps.Items.Count != 5 || window._qualityMenu.Items.Last() is not MenuItem presets ||
                            presets.Items.Count != Enum.GetValues<VideoExperiencePreset>().Length)
                            throw new IOException("Missing live quality menu");
                        int targetFps = attempt.CurrentQuality?.FramesPerSecond == 15 ? 30 : 15;
                        var choice = (MenuItem)fps.Items[targetFps == 15 ? 0 : 1]!;
                        choice.RaiseEvent(new(MenuItem.ClickEvent));
                        var updated = library.Load().Single().Preferences;
                        if (updated.FramesPerSecond != targetFps || updated.AutomaticVideoQuality || updated.Zoom != 137)
                            throw new IOException("Manual FPS not saved independently of zoom");
                        Console.WriteLine("PASS live FPS menu, presets and device persistence");
                        if (window._hud.Text?.Contains("— FPS") != false)
                            throw new IOException("Toolbar rates did not refresh");
                    }
                    else if (!inputMarker && !login && zoomChanged)
                    {
                        if (window._view.Zoom != 137 || window._customZoom.Text != "137")
                            throw new IOException("Custom zoom was lost on reconnect");
                        if (attempt.Microphone is not { Gain: .25, Muted: true, DeviceId: "synthetic-input", Capture: null })
                            throw new IOException("Microphone settings or opt-in changed during reconnect");
                        zoomRestored = true;
                    }
                    window.RefreshSecureAttention();
                    if (window._secureAttention.IsVisible != secureAttention)
                        throw new IOException("Wrong locked console shortcut visibility");
                    if (secureAttention)
                    {
                        if (!attempt.CanSendSecureAttention || !attempt.SendSecureAttention())
                            throw new IOException("Authorized locked console action unavailable");
                    }
                    else if (attempt.CanSendSecureAttention || attempt.SendSecureAttention() || attempt.TryInput(new("sas")))
                        throw new IOException("Unnegotiated secure attention accepted");
                    beforeDisconnect?.Invoke();
                }, ct) { Wallpaper = inputMarker ? null : DesktopLibraryContracts.WallpaperSample() };
                async Task SaveAndConnect()
                {
                    window._connect.RaiseEvent(new(Button.ClickEvent));
                    if (window.Title != "Edited fixture — RelaxDesk" || window._lifetime is null || window.Owner is not null || !window.ShowInTaskbar ||
                        window._managerOwner is not { } manager || !IsWindowEnabled(manager.TryGetPlatformHandle()!.Handle) ||
                        library.Load().Single() is not { Name: "Edited fixture", CredentialId: null, VerifiedHostFingerprint: null } edited ||
                        edited.Id != record.Id || edited.Endpoint != endpoint || edited.UserName != user)
                        throw new IOException("Save and connect did not hand off the saved profile");
                    // Connect disposes its async log before the button handler restores the form.
                    while (window._lifetime is not null || window._toolbarActive) await Task.Delay(20, ct);
                }

                async Task StartAndRun(int count, bool endAfterSignIn = false, bool wrongGrant = false, bool fromEditor = false)
                {
                    running = fromEditor ? SaveAndConnect() : window.Connect(endpoint.Address, endpoint.Port, null);
                    for (int i = 1; i <= count; i++)
                    {
                        var step = fixture.Desktop(i, endAfterSignIn, wrongGrant && i == 3, window._inputMarkerProbe, desktopReconnect, secureAttention);
                        if (await Task.WhenAny(step, running) == running && !step.IsCompleted)
                        {
                            await running;
                            throw new IOException($"Ended early on step {i}: {window._status.Text}");
                        }
                        await step;
                    }
                    await running.WaitAsync(ct);
                    if (listener.Pending() || window._current is not null || window._video.Surface.Handle != 0)
                        throw new IOException("Unexpected retry or retained native window");
                }

                if (inputMarker)
                {
                    await StartAndRun(1);
                    Console.WriteLine("PASS Avalonia software input to first GPU submission");
                    result = 0;
                    return;
                }
                async Task AnswerFingerprint(Task login, bool accept)
                {
                    Window? prompt;
                    while ((prompt = app.Windows.SingleOrDefault(item => item.Owner == window &&
                        item.Title == Strings.Get("Desktop.VerifyPin"))) is null)
                    {
                        if (login.IsCompleted) { await login; throw new IOException("First sign-in skipped fingerprint prompt"); }
                        await Task.Delay(20, ct);
                    }
                    if (prompt.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text != pin ||
                        library.Load().Single() is not { VerifiedHostFingerprint: null, CredentialId: null })
                        throw new IOException("Unexpected first-contact trust");
                    prompt.GetVisualDescendants().OfType<Button>().Single(item =>
                        Equals(item.Content, Strings.Get(accept ? "Desktop.ConfirmPin" : "Common.Cancel")))
                        .RaiseEvent(new(Button.ClickEvent));
                }
                var rejectedLogin = window.Connect(endpoint.Address, endpoint.Port, null);
                running = rejectedLogin;
                using (var rejected = await listener.AcceptTcpClientAsync(ct))
                await using (var tls = new System.Net.Security.SslStream(rejected.GetStream()))
                {
                    await tls.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions
                        { ServerCertificate = cert }, ct);
                    await AnswerFingerprint(running, false);
                    if (await tls.ReadAsync(new byte[1], ct) != 0 || await rejectedLogin.WaitAsync(ct) == 0 ||
                        library.Load().Single() is not { VerifiedHostFingerprint: null, CredentialId: null })
                        throw new IOException("Rejected fingerprint resulted in login data or stored trust");
                }
                Console.WriteLine("PASS first-contact rejection sends no login bytes and stores no trust");
                // The scripted TLS listener accepts only the login and its media attachments.
                var manager = new SessionWindow(null, library, manager: true) { AutomaticPresence = false };
                manager.Show();
                main.Hide();
                manager.OpenDevice(library.Load().Single(), edit: true);
                window = manager._sessions[record.Id];
                await Task.Delay(100, ct);
                if (window.Owner != manager || !window._pendingHint.IsVisible || !string.IsNullOrEmpty(window._password.Text))
                    throw new IOException("Editor did not reopen the pending login");
                window._computerName.Text = "Edited fixture";
                window._network.SelectedIndex = 1;
                var firstLogin = StartAndRun(3, fromEditor: true);
                await AnswerFingerprint(firstLogin, true);
                await firstLogin;
                if (window._connectionFailed || manager._sessions[record.Id] != window || window._selectedLogin?.Id != record.Id ||
                    window._selectedLogin.Name != "Edited fixture" || !window.IsVisible ||
                    window.Title != Label("Edit") || window._editorSubtitle.Text != "Edited fixture")
                    throw new IOException("Editor lost the saved login after terminal takeover");
                Console.WriteLine("PASS editor save and connect button, TLS login, desktop handoff and manager reactivation");
                if (verifiedStatistics is not { IsVisible: false, Sample: null, FullReport: null, ShareReport: null } ||
                    window._statisticsWindow is not null || window._statistics.IsEnabled ||
                    window._hudTimer != null || window._hud.IsVisible || window._hud.Text != null)
                    throw new IOException("Statistics survived the end of a session");
                Console.WriteLine("PASS statistics window lifetime, live samples, four tabs and private diagnostic export");
                if (!zoomRestored) throw new IOException("No zoom restoration observed");
                Console.WriteLine("PASS microphone device, gain and mute restored without capture");
                Console.WriteLine("PASS live custom zoom persistence and desktop handoff");
                var enrolled = library.Load().Single();
                if (enrolled.VerifiedHostFingerprint != pin || library.ReadPassword(enrolled, enrolled, user) != password ||
                    library.PendingPassword(record, record, user) is not null)
                    throw new IOException("First login did not transition to pinned credentials");
                window._selectedLogin = enrolled;
                Console.WriteLine("PASS memory-only password, full fingerprint confirmation and verified vault enrollment");
                if (window._status.Text != Strings.Get("Admission.Replaced"))
                    throw new IOException("Missing takeover notice");
                if (library.ReadWallpaper(record.Id)?.SequenceEqual(fixture.Wallpaper!) != true)
                    throw new IOException("Missing negotiated desktop wallpaper");
                Console.WriteLine("PASS authenticated wallpaper transfer with isolated storage");
                secureAttention = true;
                await StartAndRun(1);
                secureAttention = false;
                Console.WriteLine("PASS secure attention only for explicitly authorized synthetic locked console");
                await StartAndRun(1, endAfterSignIn: true);
                if (window._status.Text != Strings.Get("Desktop.LoginEnded")) throw new IOException("Failed to honor login-only approval");
                await StartAndRun(3, wrongGrant: true);
                if (window._status.Text != Strings.Get("Ui.ConnectionLifecycle.Text296")) throw new IOException("Wrong grant accepted");
                desktopReconnect = true;
                loginGeneration = 0;
                window.SetToolbar(true);
                await StartAndRun(2);
                window.SetToolbar(false);
                Console.WriteLine("PASS sign-in cover without pixels, desktop still, input gate and fresh presentation");
                if (window._status.Text != Strings.Get("Admission.Replaced"))
                    throw new IOException("Lost delayed takeover notice after media EOF");
                Console.WriteLine("PASS ordinary TLS desktop reconnect-only, fresh input and delayed terminal takeover");

                var control = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var failedProbe = DesktopAttempt.PreferTerminalNotice(control.Task, new IOException("probe"), false, 1, ct);
                if (failedProbe.IsCompleted) throw new IOException("Skipped control notice grace period");
                control.SetException(new RemoteSessionEndedException(SessionEndReason.ReplacedByViewer));
                try { await failedProbe; throw new IOException("Ignored terminal takeover"); }
                catch (RemoteSessionEndedException error) when (error.Reason == SessionEndReason.ReplacedByViewer) { }
                Console.WriteLine("PASS control takeover takes precedence over transient probe failure");
                // Simulate another window editing the same saved entry while video is live.
                var other = new DesktopLibrary(root.FullName);
                foreach (bool forget in new[] { false, true })
                {
                    loginGeneration = 0;
                    beforeDisconnect = () =>
                    {
                        var saved = other.Load().Single();
                        if (forget) other.Forget(saved);
                        else other.SetPassword(saved, null);
                    };
                    await StartAndRun(1);
                    if (window._status.Text != Strings.Get("Ui.ConnectionLifecycle.Text296"))
                        throw new IOException("Revoked login was reused for automatic recovery");
                    if (!forget)
                    {
                        other.SetPassword(other.Load().Single(), password);
                        window._selectedLogin = library.Load().Single();
                    }
                }
                if (library.Load().Length != 0 || library.ReadWallpaper(record.Id) is not null)
                    throw new IOException("Revoked host was recreated");
                var diagnostics = await File.ReadAllTextAsync(library.LogPath, ct);
                if (new[] { user, password, pin, endpoint.Address }.Any(value => diagnostics.Contains(value, StringComparison.OrdinalIgnoreCase)) ||
                    new[] { "Connecting", "Connected", "Retrying", "Finished", "frames" }.Any(name => !diagnostics.Contains("operation=" + name)))
                    throw new IOException("Missing session diagnostics or sensitive information logged");
                Console.WriteLine("PASS diagnostic lifecycle, reconnect and login privacy");
                Console.WriteLine("PASS saved password removal and trust revocation both blocked recovery before TLS");
                Console.WriteLine("PASS login-only termination, wrong grant rejection and native teardown");
                Console.WriteLine("PASS Avalonia stored login, TLS sign-in EOF, pending desktop, fresh input and terminal takeover");
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine($"{error} status={window._status.Text}"); }
            finally
            {
                window.Disconnect();
                if (running is not null)
                {
                    try { await running; }
                    catch (Exception error) { Console.Error.WriteLine(error); result = 1; }
                }
                foreach (var entry in library.Load()) library.Forget(entry);
                root.Delete(true);
                app.Shutdown(result);
            }
        };
        return main;
    }
}
