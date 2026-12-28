using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

internal static class RelayAssociationChecks
{
    internal static async Task Run()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var registrations = new RelayControlClaims();
        var locals = new List<TcpClient>();
        var incoming = new List<TcpClient>();
        var owners = new List<RelayControlOwner>();
        var tokens = new List<string>();
        int[] calls = new int[7];
        try
        {
            for (int i = 0; i < calls.Length; i++)
            {
                int index = i;
                var local = new TcpClient();
                locals.Add(local);
                await local.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
                var accepted = await listener.AcceptTcpClientAsync(ct);
                incoming.Add(accepted);
                var owner = new RelayControlOwner(local, i == 5 ? -1 : Environment.ProcessId, async (pipe, token) =>
                {
                    Interlocked.Increment(ref calls[index]);
                    await pipe.WriteAsync(new byte[] { (byte)index }, token);
                    await pipe.ReadExactlyAsync(new byte[1], token);
                }, ct);
                owners.Add(owner);
                await owner.WritePrefix(local.GetStream(), ct);
                tokens.Add(await RelayControlClaims.ReadPrefix(accepted, ct) ?? throw new IOException("Missing prefix"));
            }
            foreach (var owner in owners.AsEnumerable().Reverse())
                registrations.Register(owner.Registration.Split(' '));

            async Task<Stream> Approve(int i)
            {
                var pipe = await registrations.ClaimApproved(tokens[i], incoming[i], ct) ?? throw new IOException("Missing proxy");
                var marker = new byte[1];
                await pipe.ReadExactlyAsync(marker, ct);
                if (marker[0] != i) throw new IOException("Wrong Control owner");
                return pipe;
            }

            using var second = await Approve(1);
            using var first = await Approve(0);
            if (await registrations.ClaimApproved(tokens[0], incoming[0], ct) is not null ||
                await registrations.ClaimApproved(tokens[2], incoming[3], ct) is not null ||
                await registrations.ClaimApproved(tokens[4], incoming[4], new CancellationToken(true)) is not null ||
                await registrations.ClaimApproved(tokens[5], incoming[5], ct) is not null ||
                await new RelayControlClaims().ClaimApproved(tokens[6], incoming[6], ct) is not null)
                throw new IOException("Unexpected relay proxy claim");
            // Failed authentication never invokes ClaimApproved. Closing the tunnel
            // must also revoke the endpoint if a registration was already queued.
            await owners[6].DisposeAsync();
            owners.RemoveAt(6);
            if (await registrations.ClaimApproved(tokens[6], incoming[6], ct) is not null)
                throw new IOException("Late claim reached a closed Control");
            first.Dispose();
            await owners[0].DisposeAsync();
            owners.RemoveAt(0);
            await second.WriteAsync(new byte[] { 1 }, ct);
            if (!calls.SequenceEqual([1, 1, 0, 0, 0, 0, 0])) throw new IOException("Unauthorized proxy call");
            Console.WriteLine("PASS reversed authorization, cross-claim, duplicate, PID, cancellation, restart and Control isolation");
        }
        finally
        {
            foreach (var owner in owners) await owner.DisposeAsync();
            foreach (var local in locals) local.Dispose();
            foreach (var accepted in incoming) accepted.Dispose();
        }
    }
}
