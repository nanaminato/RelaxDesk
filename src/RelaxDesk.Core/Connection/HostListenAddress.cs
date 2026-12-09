using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Core.Connection;

public static class HostListenAddress
{
    public const string Automatic = "auto";
    public const string AllIPv4 = "0.0.0.0";
    public const string AllIPv6 = "::";

    public static bool TryParse(string value, [NotNullWhen(true)] out IPAddress? address)
    {
        value = value.Trim();
        if (!IPAddress.TryParse(value, out address)) return false;
        if (address.Equals(IPAddress.IPv6Any)) return value == AllIPv6;
        address = Normalize(address);
        return !address.Equals(IPAddress.Any) || value == AllIPv4;
    }

    public static bool TryParseSelection(string value, [NotNullWhen(true)] out IPAddress? address, out bool automatic)
    {
        automatic = value.Trim().Equals(Automatic, StringComparison.OrdinalIgnoreCase);
        if (!automatic) return TryParse(value, out address);
        address = Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any;
        return true;
    }

    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public static TcpListener CreateListener(IPAddress address, int port, bool dualMode = false)
    {
        var listener = new TcpListener(address, port);
        try
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                listener.Server.DualMode = dualMode;
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    public static TcpListener[] StartListeners(IPAddress address, int port, bool automatic, int backlog) =>
        StartListeners(address, port, automatic, backlog, Socket.OSSupportsIPv6, CreateListener);

    internal static TcpListener[] StartListeners(IPAddress address, int port, bool automatic, int backlog,
        bool supportsIPv6, Func<IPAddress, int, bool, TcpListener> createListener)
    {
        if (!automatic) return [Start(address, port)];
        if (!supportsIPv6) return [Start(IPAddress.Any, port)];

        try { return [Start(IPAddress.IPv6Any, port, dualMode: true)]; }
        catch (SocketException error) when (UnsupportedStack(error)) { }

        TcpListener ipv4 = Start(IPAddress.Any, port);
        try
        {
            return [Start(IPAddress.IPv6Any, ((IPEndPoint)ipv4.LocalEndpoint).Port), ipv4];
        }
        catch (SocketException error) when (UnsupportedStack(error)) { return [ipv4]; }
        catch
        {
            ipv4.Dispose();
            throw;
        }

        TcpListener Start(IPAddress target, int targetPort, bool dualMode = false)
        {
            var listener = createListener(target, targetPort, dualMode);
            try
            {
                listener.Start(backlog);
                return listener;
            }
            catch
            {
                listener.Dispose();
                throw;
            }
        }
    }

    private static bool UnsupportedStack(SocketException error) => error.SocketErrorCode is
        SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported or
        SocketError.ProtocolOption or SocketError.OperationNotSupported or SocketError.InvalidArgument or
        SocketError.AddressNotAvailable;
}
