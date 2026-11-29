using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Core;

/// <summary>
/// Narrow loopback relay. The Windows RDP client refuses a connection whose
/// destination is loopback <em>and</em> port 3389 on current builds, so the
/// local session attachment connects to a private relay port instead. The relay
/// can only ever forward to 127.0.0.1 and only accepts 127.0.0.1 peers; it is
/// never a general-purpose port forwarder.
/// </summary>
public sealed class LoopbackTcpRelay : IAsyncDisposable
{
    public const int MaxConnections = 8;
    readonly TcpListener listener;
    readonly CancellationTokenSource stop = new();
    readonly List<Task> transfers = new();
    readonly object sync = new();
    readonly int targetPort;
    int accepted, active, disposed, lastTargetSourcePort, listening = 1;
    Task accept = Task.CompletedTask;

    LoopbackTcpRelay(TcpListener listener, int targetPort, int listenPort)
    {
        this.listener = listener;
        this.targetPort = targetPort;
        ListenPort = listenPort;
    }

    public int ListenPort { get; }
    public int TargetPort => targetPort;
    public int Accepted => Volatile.Read(ref accepted);
    public int LastTargetSourcePort => Volatile.Read(ref lastTargetSourcePort);
    public bool IsListening => Volatile.Read(ref listening) != 0;

    /// <summary>Stops new connections while existing transfers continue.</summary>
    public void StopAccepting()
    {
        if (Interlocked.Exchange(ref listening, 0) != 0) listener.Stop();
    }

    public static LoopbackTcpRelay Start(int targetPort, int listenPort = 0)
    {
        if (targetPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(targetPort));
        if (listenPort is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(listenPort));
        var listener = new TcpListener(IPAddress.Loopback, listenPort);
        listener.Server.NoDelay = true;
        listener.Start(4);
        var relay = new LoopbackTcpRelay(listener, targetPort, ((IPEndPoint)listener.LocalEndpoint).Port);
        relay.accept = relay.AcceptLoop(relay.stop.Token);
        return relay;
    }

    async Task AcceptLoop(CancellationToken token)
    {
        while (IsListening && !token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            if (!IsListening) { client.Dispose(); return; }
            Interlocked.Increment(ref accepted);
            if (Interlocked.Increment(ref active) > MaxConnections)
            {
                // Never fan out more than the bound RDP client count.
                Interlocked.Decrement(ref active);
                client.Dispose();
                continue;
            }
            client.NoDelay = true;
            var transfer = Transfer(client, token);
            lock (sync) transfers.Add(transfer);
            _ = transfer.ContinueWith(completed =>
            {
                Interlocked.Decrement(ref active);
                lock (sync) transfers.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    async Task Transfer(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            using var target = new TcpClient { NoDelay = true };
            int sourcePort = 0;
            try
            {
                await target.ConnectAsync(IPAddress.Loopback, targetPort, token);
                sourcePort = ((IPEndPoint)target.Client.LocalEndPoint!).Port;
                Volatile.Write(ref lastTargetSourcePort, sourcePort);
                using var upstream = client.GetStream();
                using var downstream = target.GetStream();
                var toTarget = Copy(upstream, downstream, token);
                var toClient = Copy(downstream, upstream, token);
                await Task.WhenAny(toTarget, toClient);
                // Half-close both directions so the peer observes a clean end.
                try { client.Client.Shutdown(SocketShutdown.Send); } catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
                try { target.Client.Shutdown(SocketShutdown.Send); } catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
                await Task.WhenAll(toTarget, toClient);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
            finally
            {
                if (sourcePort != 0) Interlocked.CompareExchange(ref lastTargetSourcePort, 0, sourcePort);
            }
        }
    }

    static async Task Copy(NetworkStream from, NetworkStream to, CancellationToken token)
    {
        byte[] buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                int read = await from.ReadAsync(buffer, token);
                if (read == 0) return;
                await to.WriteAsync(buffer.AsMemory(0, read), token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        StopAccepting();
        await stop.CancelAsync();
        try { await accept; } catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        Task[] pending;
        lock (sync) pending = transfers.ToArray();
        try { await Task.WhenAll(pending); } catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        stop.Dispose();
    }
}
