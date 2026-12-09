using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Host.Session;

internal static class HostMediaPorts
{
    public const string Variable = "RELAXDESK_QUIC_PORT_RANGE";
    public const string DscpVariable = "RELAXDESK_QUIC_DSCP";

    public static byte? ParseDscp(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out byte value) && value <= 63)
            return value;
        throw new ArgumentException($"{DscpVariable} must be a whole number from 0 to 63.");
    }

    public static (int First, int Last) Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return default;
        string[] parts = text.Split('-', 3, StringSplitOptions.TrimEntries);
        switch (parts)
        {
            case [var single] when Port(single, out int port):
                return (port, port);
            case [var start, var end] when Port(start, out int first) && Port(end, out int last) &&
                                           last >= first && last - first < 32:
                return (first, last);
            default:
                throw new ArgumentException($"{Variable} must be a UDP port or an ascending range of up to 32 UDP ports.");
        }
    }

    private static bool Port(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    public static void Verify()
    {
        if (ParseDscp(null) is not null || ParseDscp("0") != 0 || ParseDscp("63") != 63)
            throw new InvalidOperationException("Unexpected Host QUIC DSCP bounds.");
        try
        {
            ParseDscp("64");
            throw new InvalidOperationException("Out-of-range Host QUIC DSCP was accepted.");
        }
        catch (ArgumentException) { }
        if (Parse(null) != (0, 0) || Parse("48201") != (48201, 48201) ||
            Parse("48201-48232") != (48201, 48232))
            throw new InvalidOperationException("Unexpected Host QUIC media port configuration.");
        foreach (var invalid in new[] { "0", "65536", "48202-48201", "48201-48233", "1-2-3" })
        {
            try { Parse(invalid); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("Invalid Host QUIC media port configuration accepted.");
        }
        using var busy = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
        busy.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int first = ((IPEndPoint)busy.Client.LocalEndPoint!).Port;
        using var occupied = new HostMediaIdentity(mediaPorts: (first, first));
        try
        {
            using var unexpected = occupied.Listen(IPAddress.Loopback);
            throw new InvalidOperationException("Host QUIC media listener escaped its configured port.");
        }
        catch (IOException error) when (error.Data["QuicStatus"] is unchecked((int)0x80072740)) { }

        using var identity = new HostMediaIdentity(mediaPorts: (first, first + 1));
        using var listener = identity.Listen(IPAddress.Loopback);
        if (listener.Port != first + 1)
            throw new InvalidOperationException("Host QUIC media listener did not skip the occupied port.");
        Console.WriteLine("PASS Host QUIC media port parsing and native in-range listener selection");
    }
}
