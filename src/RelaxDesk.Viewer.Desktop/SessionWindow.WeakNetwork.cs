using Avalonia.Controls.ApplicationLifetimes;
using RelaxDesk.Core.Connection;
using RelaxDesk.Viewer.Verification;

namespace RelaxDesk.Viewer.Desktop;

internal sealed partial class SessionWindow
{
    private WeakNetworkProbe? _weakProbe;

    internal static SessionWindow WeakNetwork(IClassicDesktopStyleApplicationLifetime app, string host, string profile)
    {
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Weak-Library-");
        var library = new DesktopLibrary(root.FullName);
        var window = new SessionWindow(null, library);
        window._connect.IsEnabled = false;
        window._weakProbe = new("avalonia", profile);
        window.Opened += async (_, _) =>
        {
            int result = 1;
            try
            {
                await window._weakProbe.Run(host, (port, pin, user, password) =>
                {
                    var endpoint = ConnectionHistory.Endpoint("127.0.0.1", port);
                    window._selectedLogin = library.Remember(endpoint, user, pin, null);
                    window._user.Text = user;
                    window._password.Text = password;
                    window._network.SelectedIndex = 0;
                    return window.Connect(endpoint.Address, port, null);
                }, window.Disconnect, () => window._current?.Files?.QueueForVerification);
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine($"{error} status={window._status.Text}"); }
            finally
            {
                foreach (var entry in library.Load()) library.Forget(entry);
                root.Delete(true);
                app.Shutdown(result);
            }
        };
        return window;
    }
}
