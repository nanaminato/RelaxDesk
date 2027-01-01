using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Windows.Viewer;

internal static class ViewerGuestRoute
{
    // A direct-only decision must never open a Relay stream as fallback.
    internal static async Task<GuestDirectTransport?> Open(DeviceRelayTarget? route, ConnectionPathPreference preference,
        Func<DeviceDirectorySettings, ECDsa> openKey, CancellationToken token)
    {
        if (route is null || preference != ConnectionPathPreference.Automatic ||
            !await DeviceDirectoryClient.RequiresDirect(route.Directory, openKey, token).ConfigureAwait(false))
            return null;

        return await GuestDirectTransport.Connect(route, token, WindowsQuicDatagrams.Connect).ConfigureAwait(false);
    }
}
