using System.Net.Sockets;

namespace RelaxDesk.Core.Rendezvous;

internal sealed partial class RelayMediaGrant(Uri origin, string credential, HttpMessageInvoker http)
{
    internal Uri Origin { get; } = origin;
    internal string Credential { get; } = credential;
    public override string ToString() => "RelayMediaGrant (redacted)";
}

internal sealed class RelayHostProcess(int child, Func<string, Task> register)
{
    internal async Task<RelayControlOwner?> Attach(TcpClient local, RelayMediaGrant grant,
        CancellationToken lifetime, CancellationToken opening)
    {
        if (!OperatingSystem.IsWindows() || child <= 0) return null;
        RelayControlOwner? owner = null;
        try
        {
            owner = new RelayControlOwner(local, child, grant.Serve, lifetime);
            await register(owner.Registration).WaitAsync(TimeSpan.FromMilliseconds(500), opening);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or
            InvalidOperationException or OperationCanceledException)
        {
            if (owner is not null) await owner.DisposeAsync();
            return null;
        }
        try
        {
            await owner.WritePrefix(local.GetStream(), opening);
            return owner;
        }
        catch
        {
            await owner.DisposeAsync();
            throw;
        }
    }
}

internal static class RelayProxyProtocol
{
    internal static async Task<bool> Check(Stream proxy, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
            await proxy.WriteAsync(new byte[] { 1 }, deadline.Token);
            var reply = new byte[1];
            return await proxy.ReadAsync(reply, deadline.Token) == 1 && reply[0] == 1;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
        { return false; }
    }

    // Association probe only. Unsupported requests close the local capability, never the WSS tunnel.
    internal static async Task Serve(this RelayMediaGrant grant, Stream pipe, CancellationToken cancellation)
    {
        var request = new byte[1];
        if (await pipe.ReadAsync(request, cancellation) == 1 && request[0] == 1)
            await pipe.WriteAsync(new byte[] { 1 }, cancellation);
    }
}
