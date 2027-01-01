using System.Security.Cryptography;
using System.Windows;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private WeakNetworkProbe? _weakProbe;

    internal static void VerifyWeakNetwork(Application app, string host, string profile)
    {
        var window = new ViewerWindow(null, managed: true) { ShowActivated = false };
        window.ConfigureManagedSessionFixture();
        window._preferences = RelaxDesk.Windows.Connection.ViewerPreferences.OfficeDefaults;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        window._sessionDeviceKeyForVerification = () => ECDsa.Create(key.ExportParameters(true));
        window._weakProbe = new("wpf", profile);
        window.Loaded += async (_, _) =>
        {
            try
            {
                await window._weakProbe.Run(host, (port, pin, user, password) =>
                    window.RunConnection(new ConnectionTarget("127.0.0.1", port, true, pin, password,
                        SessionCapabilities.All, Network: NetworkMode.Auto, FullControl: true, UserName: user)),
                    () => window.StopConnection(), () => window._fileQueue);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{error} viewer={window.ConnectionMessage} failure={window._lastPipelineFailure?.Error}");
                Environment.ExitCode = 1;
            }
            finally { window.Close(); }
        };
        app.Run(window);
    }
}
