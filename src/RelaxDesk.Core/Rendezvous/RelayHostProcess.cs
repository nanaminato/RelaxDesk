using System.Buffers.Binary;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Net.NetworkInformation;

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

    // Only the authenticated Host process can name a loopback listener for this Control.
    internal static async Task<long> Register(Stream pipe, long sequence, int port, CancellationToken ct)
    {
        byte[] command = new byte[11];
        command[0] = 2;
        BinaryPrimitives.WriteInt64LittleEndian(command.AsSpan(1), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(command.AsSpan(9), checked((ushort)port));
        await pipe.WriteAsync(command, ct);
        await pipe.ReadExactlyAsync(command.AsMemory(0, 8), ct);
        return BinaryPrimitives.ReadInt64LittleEndian(command);
    }

    internal static async Task Release(Stream pipe, long sequence, CancellationToken ct)
    {
        byte[] command = new byte[9];
        command[0] = 3;
        BinaryPrimitives.WriteInt64LittleEndian(command.AsSpan(1), sequence);
        await pipe.WriteAsync(command, ct);
    }

    internal static async Task Serve(this RelayMediaGrant grant, Stream pipe, CancellationToken cancellation)
    {
        var request = new byte[10];
        if (await pipe.ReadAsync(request.AsMemory(0, 1), cancellation) != 1 || request[0] != 1) return;
        await pipe.WriteAsync(new byte[] { 1 }, cancellation);
        RelayUdpProxy? active = null;
        long highWater = 0;
        void Recheck(object? sender, EventArgs change) => grant.RecheckRoute();
        NetworkChange.NetworkAddressChanged += Recheck;
        try
        {
            while (await pipe.ReadAsync(request.AsMemory(0, 1), cancellation) == 1)
            {
                byte command = request[0];
                if (command is not (2 or 3)) return;
                await pipe.ReadExactlyAsync(request.AsMemory(0, command == 2 ? 10 : 8), cancellation);
                long sequence = BinaryPrimitives.ReadInt64LittleEndian(request);
                if (command == 3)
                {
                    if (sequence == highWater && active is not null)
                    {
                        await active.DisposeAsync();
                        active = null;
                    }
                    continue;
                }
                int port = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(8));
                if (sequence <= highWater || port == 0 || active is not null) return;
                highWater = sequence;
                long response;
                try
                {
                    active = await grant.Register(sequence, port, cancellation);
                    response = active.BytesPerSecond;
                }
                catch (AuthenticationException) { response = -1; }
                catch (Exception e) when (!cancellation.IsCancellationRequested &&
                    e is IOException or SocketException or OperationCanceledException) { response = 0; }
                BinaryPrimitives.WriteInt64LittleEndian(request, response);
                await pipe.WriteAsync(request.AsMemory(0, 8), cancellation);
            }
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= Recheck;
            if (active is not null) await active.DisposeAsync();
        }
    }
}
