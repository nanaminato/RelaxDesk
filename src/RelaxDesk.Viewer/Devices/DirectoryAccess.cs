using System.Net;
using System.Net.Http;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Devices;

internal static class DirectoryAccess
{
    public static async Task<ViewerAccessState?> StatusAsync(DeviceDirectorySettings settings, CancellationToken cancellation)
    {
        using var client = new DeviceDirectoryClient(settings) { OpenViewerKey = () => WindowsDeviceKey.OpenViewer(settings) };
        try { return await client.Status(cancellation); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
    }
}
