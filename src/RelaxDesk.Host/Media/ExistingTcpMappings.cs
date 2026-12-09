using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace RelaxDesk.Host.Media;

internal static class ExistingTcpMappings
{
    private static readonly Lock Sync = new();
    private static Task<Mapping[]>? _lookup;
    private static long _started;

    internal sealed record Mapping(bool Enabled, string Protocol, string InternalClient, int InternalPort,
        string ExternalAddress, int ExternalPort);

    public static async Task<IPEndPoint[]> Discover(IPEndPoint listener, bool dualMode, CancellationToken cancellation)
    {
        if (listener.AddressFamily == AddressFamily.InterNetworkV6 && !dualMode || IPAddress.IsLoopback(listener.Address)) return [];
        Task<Mapping[]> pending;
        lock (Sync)
        {
            if (_lookup is null || _lookup.IsCompleted && Environment.TickCount64 - _started >= 30_000)
            {
                _started = Environment.TickCount64;
                _lookup = Task.Run(ReadMappings);
            }
            pending = _lookup;
        }

        try
        {
            var mappings = await pending.WaitAsync(TimeSpan.FromMilliseconds(200), cancellation);
            var addresses = listener.Address.Equals(IPAddress.Any) || listener.Address.Equals(IPAddress.IPv6Any)
                ? NetworkInterface.GetAllNetworkInterfaces().Where(nic => nic.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(nic => nic.GetIPProperties().UnicastAddresses).Select(entry => entry.Address)
                : new[] { listener.Address };
            return Select(mappings, addresses, listener.Port);
        }
        catch (Exception error) when (error is TimeoutException or NetworkInformationException) { return []; }
    }

    internal static IPEndPoint[] Select(IEnumerable<Mapping> mappings, IEnumerable<IPAddress> addresses, int port)
    {
        var local = addresses.Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address)).ToHashSet();
        return mappings.Where(mapping => mapping.Enabled && mapping.InternalPort == port &&
                string.Equals(mapping.Protocol, "TCP", StringComparison.OrdinalIgnoreCase) &&
                IPAddress.TryParse(mapping.InternalClient, out var address) && local.Contains(address))
            .Select(mapping => IPAddress.TryParse(mapping.ExternalAddress, out var address) &&
                address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) &&
                address.GetAddressBytes()[0] is > 0 and < 224 && mapping.ExternalPort is > 0 and <= 65535
                    ? new IPEndPoint(address, mapping.ExternalPort) : null)
            .OfType<IPEndPoint>().Distinct().Take(4).ToArray();
    }

    private static Mapping[] ReadMappings()
    {
        List<Mapping> mappings = [];
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.NATUPnP", throwOnError: false);
            if (type is null || Activator.CreateInstance(type) is not { } nat) return [];
            try
            {
                object? collection = ((dynamic)nat).StaticPortMappingCollection;
                if (collection is null) return [];
                try
                {
                    foreach (object mapping in ((IEnumerable)collection).Cast<object>().Take(256))
                    {
                        try
                        {
                            dynamic row = mapping;
                            mappings.Add(new((bool)row.Enabled, (string)row.Protocol, (string)row.InternalClient,
                                (int)row.InternalPort, (string)row.ExternalIPAddress, (int)row.ExternalPort));
                        }
                        catch (Exception error) when (error is COMException or RuntimeBinderException) { }
                        finally { Release(mapping); }
                    }
                }
                finally { Release(collection); }
            }
            finally { Release(nat); }
        }
        catch (Exception error) when (error is COMException or RuntimeBinderException or InvalidCastException) { }
        return [.. mappings];
    }

    private static void Release(object value)
    {
        if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }
}
