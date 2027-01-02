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
        window.Opened += async (_, _) =>
        {
            int result = 1;
            Task<int>? running = null;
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
                var record = library.Remember(endpoint, user, pin, null);
                library.SetPassword(record, password);
                window._selectedLogin = library.Load().Single();
                window._user.Text = user;
                window._network.SelectedIndex = 1;
                using var identity = new DesktopIdentity(record, true);
                using var key = identity.Open();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var ct = timeout.Token;
                long loginGeneration = 0;
                bool desktopReconnect = false;
                Action? beforeDisconnect = null;
                var fixture = new SignInHost(listener, cert, key, user, password, () =>
                {
                    if (window._video.Surface.Generation == loginGeneration)
                        throw new IOException("Sign-in native child reused");
                    if (window._current?.InputReady == true || window._current?.Submitted != 0)
                        throw new IOException("Retained sign-in presentation or input");
                }, (login, move) =>
                {
                    var attempt = window._current ?? throw new IOException("Missing desktop");
                    if ((attempt.Files is null) != login || !attempt.InputReady || !attempt.TryInput(move))
                        throw new IOException("Incorrect permissions or stale input");
                    if (login || desktopReconnect && loginGeneration == 0) loginGeneration = window._video.Surface.Generation;
                    else if (loginGeneration == 0 || loginGeneration == window._video.Surface.Generation) throw new IOException("Missing sign-in desktop");
                    beforeDisconnect?.Invoke();
                    return Task.CompletedTask;
                }, ct) { Wallpaper = inputMarker ? null : DesktopLibraryContracts.WallpaperSample() };
                async Task StartAndRun(int count, bool endAfterSignIn = false, bool wrongGrant = false)
                {
                    running = window.Connect(endpoint.Address, endpoint.Port, null);
                    for (int i = 1; i <= count; i++)
                    {
                        var step = fixture.Desktop(i, endAfterSignIn, wrongGrant && i == 3, window._inputMarkerProbe, desktopReconnect);
                        if (await Task.WhenAny(step, running) == running && !step.IsCompleted)
                            throw new IOException($"Ended early on step {i}: {window._status.Text}");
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
                await StartAndRun(3);
                if (window._status.Text != Strings.Get("Desktop.Replaced"))
                    throw new IOException("Missing takeover notice");
                if (library.ReadWallpaper(record.Id)?.SequenceEqual(fixture.Wallpaper!) != true)
                    throw new IOException("Missing negotiated desktop wallpaper");
                Console.WriteLine("PASS authenticated wallpaper transfer with isolated storage");
                await StartAndRun(1, endAfterSignIn: true);
                if (window._status.Text != Strings.Get("Desktop.LoginEnded")) throw new IOException("Failed to honor login-only approval");
                await StartAndRun(3, wrongGrant: true);
                if (window._status.Text != Strings.Get("Desktop.AuthFailed")) throw new IOException("Wrong grant accepted");
                desktopReconnect = true;
                loginGeneration = 0;
                await StartAndRun(2);
                if (window._status.Text != Strings.Get("Desktop.Replaced"))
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
                    if (window._status.Text != Strings.Get("Desktop.AuthFailed"))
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
                if (running is not null) await running;
                foreach (var entry in library.Load()) library.Forget(entry);
                root.Delete(true);
                app.Shutdown(result);
            }
        };
        return window;
    }
}
