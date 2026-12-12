using System.IO;
using System.Net;
using RelaxDesk.Core.Connection;
using RelaxDesk.Viewer.Devices;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Verification;

internal static class GatewayProbe
{
    // Only the socket destination changes. Never enroll the relay as a trusted device.
    internal static ViewerSmokeSettings? Create(string[] args)
    {
        if (args is not ["--gateway-probe", var host, var portText, var gateway, "tcp" or "udp" or "auto"] ||
            !int.TryParse(portText, out int port) || !ConnectionHistory.TryEndpoint(host, port, out var endpoint) ||
            !PrivateAddress(host) || !PrivateAddress(gateway) || host == gateway) return null;

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RelaxDesk", "preferences");
        var devices = new SavedComputerStore(Path.Combine(directory, "devices.json")).Load();
        var matches = devices?.Entries.Where(d => d.Endpoint == endpoint && d.Relay is null &&
            d.RequiredDirectEndpoint is null).ToArray();
        if (matches is not [var device] || string.IsNullOrEmpty(device.VerifiedHostFingerprint) ||
            device.VerifiedHostFingerprint != PasswordLoginSettings.ReadServerPin(endpoint.ToString()) ||
            new ComputerLibrary(directory).ReadCredential(device) is not { } saved) return null;

        return new(gateway, port, device.VerifiedHostFingerprint, saved.Password, Renderer: "gpu",
            Frames: 1, IdleSessionTest: true, DesktopSample: true, RequireUdp: args[4] == "udp")
            { SavedUserName = saved.UserName, GatewayProbe = true, GatewayAuto = args[4] == "auto" };
    }

    private static bool PrivateAddress(string value) =>
        IPAddress.TryParse(value, out var ip) && ip.ToString() == value &&
        ip.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];
}
