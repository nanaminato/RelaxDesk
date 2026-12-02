using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core;

namespace RelaxDesk.Host;

internal static class HostStatusFixture
{
    public static async Task Run()
    {
        // Loopback-only, ephemeral certificate and an undisclosed random password.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var shell = new ShellBridge(stop);
        using var identity = new HostMediaIdentity(persistent: false);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var password = PasswordVerifier.Create("status-fixture", Guid.NewGuid().ToString("N"));
        try
        {
            await new HostAdmission(listener, identity, shell, password, "test-deflate", null, null, null, stop.Token).Run();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
