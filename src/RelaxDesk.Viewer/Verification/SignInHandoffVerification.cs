using RelaxDesk.Windows.Verification;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private InputMarkerProbe? _inputMarkerProbe;

    // Actual Viewer, TLS and frames. Both desktops are fixtures. No Windows
    // credentials, input injection, persistent device keys or real clipboard.
    internal static void VerifySignInHandoff(Application app, bool inputMarker = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cert = SessionCertificate.Create();
        string pin = cert.GetCertHashString(HashAlgorithmName.SHA256);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var window = new ViewerWindow(null, managed: true) { ShowActivated = inputMarker };
        window.ConfigureManagedSessionFixture();
        if (inputMarker)
            window._inputMarkerProbe = new("wpf", () =>
            {
                window.Activate();
                window._nativeView!.FocusInput();
                return window._nativeView.Handle;
            });
        window._sessionDeviceKeyForVerification = () => ECDsa.Create(key.ExportParameters(true));
        var target = new ConnectionTarget("127.0.0.1", port, true, pin, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            SessionCapabilities.All, Network: NetworkMode.Tcp, FullControl: true, UserName: "fixture");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }

        var fixture = new Verification.SignInHost(listener, cert, key, target.UserName!, target.Token,
            () => Check(window._reconnectCover is { HasFrame: false }, "Login image retained during handoff"),
            async (login, move) =>
            {
                Check(window._reconnectCover is null && window._inputAuthorized &&
                    window._sessionPermissions?.Allows(SessionCapabilities.FileTransfer) == !login, "Desktop did not resume");
                // CPU viewport readiness is posted at Render priority after display-ready.
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Check(window._viewportInputReady, $"Viewport still blocked during login={login}");
                window.SendRich(move);
            }, ct);

        window.Loaded += async (_, _) =>
        {
            Task? running = null;
            try
            {
                running = window.RunConnection(target);
                if (window._inputMarkerProbe is { } probe)
                {
                    await fixture.Desktop(1, probe: probe);
                    await running.WaitAsync(ct);
                    Check(window._connectionGeneration == 1, "Unexpected reconnect");
                    Console.WriteLine("PASS WPF software input to first GPU submission");
                    return;
                }
                await fixture.Desktop(1);
                var elapsed = Stopwatch.StartNew();
                await fixture.Desktop(2);
                await fixture.Desktop(3);
                await running.WaitAsync(ct);
                Check(window.CurrentPhase == ConnectionPhase.Disconnected && window._connectionGeneration == 3,
                    "Explicit stop triggered another attempt");
                Console.WriteLine($"PASS WPF sign-in EOF, pending desktop, authenticated full session, frames, fresh input and explicit end in {elapsed.ElapsedMilliseconds} ms (loopback fixture)");
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"{e} viewer={window.ConnectionMessage} phase={window.CurrentPhase} failure={window._lastPipelineFailure?.Error}");
                Environment.ExitCode = 1;
            }
            finally
            {
                window.StopConnection();
                if (running is not null) try { await running; } catch { }
                window.Close();
            }
        };
        app.Run(window);
    }
}
