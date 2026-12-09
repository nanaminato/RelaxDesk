using System.Globalization;
using System.Net;
using System.Text;

namespace RelaxDesk.Core.Session;

/// <summary>
/// Builds the minimal .rdp file used to reconnect an existing Windows session
/// through the local machine's own RDP listener. Addresses are restricted to
/// loopback literals: this file is never meant to reach another computer.
/// </summary>
public static class RdpConnectionFile
{
    public const int MinWidth = 640, MaxWidth = 7680;
    public const int MinHeight = 480, MaxHeight = 4320;

    public static string Build(int loopbackPort, int? width = null, int? height = null, string? userName = null,
        bool redirectClipboard = false)
    {
        if (loopbackPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(loopbackPort));
        if (width is { } w && w is < MinWidth or > MaxWidth) throw new ArgumentOutOfRangeException(nameof(width));
        if (height is { } h && h is < MinHeight or > MaxHeight) throw new ArgumentOutOfRangeException(nameof(height));
        if ((width is null) != (height is null)) throw new ArgumentException("Width and height must be supplied together");
        if (userName is not null && (userName.Length > 256 || userName.Any(char.IsControl)))
            throw new ArgumentException("User name contains control characters", nameof(userName));
        var file = new StringBuilder();
        file.AppendLine("full screen:i:0");
        file.AppendLine("use multimon:i:0");
        file.AppendLine("screen mode id:i:1");
        if (width is { } desktopWidth && height is { } desktopHeight)
        {
            file.Append("desktopwidth:i:").AppendLine(desktopWidth.ToString(CultureInfo.InvariantCulture));
            file.Append("desktopheight:i:").AppendLine(desktopHeight.ToString(CultureInfo.InvariantCulture));
        }
        file.AppendLine("session bpp:i:32");
        file.AppendLine("compression:i:1");
        file.AppendLine("networkautodetect:i:0");
        file.AppendLine("bandwidthautodetect:i:0");
        file.AppendLine("connection type:i:6");
        file.AppendLine("authentication level:i:0");
        file.AppendLine("prompt for credentials:i:0");
        file.AppendLine("promptcredentialonce:i:1");
        file.AppendLine("enablecredsspsupport:i:1");
        file.AppendLine("negotiate security layer:i:1");
        file.AppendLine("autoreconnection enabled:i:1");
        file.AppendLine("smart sizing:i:0");
        file.AppendLine("displayconnectionbar:i:0");
        file.AppendLine("disable wallpaper:i:1");
        file.AppendLine("disable full window drag:i:1");
        file.AppendLine("disable menu anims:i:1");
        file.AppendLine("allow font smoothing:i:1");
        file.AppendLine("bitmap cache persistence:i:0");
        file.AppendLine("redirectclipboard:i:" + (redirectClipboard ? "1" : "0"));
        file.AppendLine("audiomode:i:2");
        file.AppendLine("redirectprinters:i:0");
        file.AppendLine("redirectcomports:i:0");
        file.AppendLine("redirectsmartcards:i:0");
        file.AppendLine("redirectposdevices:i:0");
        file.AppendLine("redirectdrives:i:0");
        file.AppendLine("keyboardhook:i:2");
        if (userName is not null) file.Append("username:s:").AppendLine(userName);
        // The final entry carries the destination; keep it last so mstsc applies it after defaults.
        file.Append("full address:s:127.0.0.1:").AppendLine(loopbackPort.ToString(CultureInfo.InvariantCulture));
        return file.ToString();
    }

    /// <summary>Validates an address/port pair before it reaches the .rdp file.</summary>
    public static bool IsLoopbackTarget(string? address, int port) =>
        port is >= 1 and <= 65535 && IPAddress.TryParse(address, out var parsed) &&
        (IPAddress.IsLoopback(parsed) || parsed.Equals(IPAddress.Loopback));
}
