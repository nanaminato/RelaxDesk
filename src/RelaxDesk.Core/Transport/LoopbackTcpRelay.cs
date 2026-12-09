using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Core.Transport;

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
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _transfers = new();
    private readonly object _sync = new();
    private readonly int _targetPort;
    private int _accepted, _active, _disposed, _lastTargetSourcePort, _listening = 1;
    private Task _accept = Task.CompletedTask;

    private LoopbackTcpRelay(TcpListener listener, int targetPort, int listenPort)
    {
        this._listener = listener;
        this._targetPort = targetPort;
        ListenPort = listenPort;
    }

    public int ListenPort { get; }
    public int TargetPort => _targetPort;
    public int Accepted => Volatile.Read(ref _accepted);
    public int LastTargetSourcePort => Volatile.Read(ref _lastTargetSourcePort);
    public bool IsListening => Volatile.Read(ref _listening) != 0;

    /// <summary>Stops new connections while existing transfers continue.</summary>
    public void StopAccepting()
    {
        if (Interlocked.Exchange(ref _listening, 0) != 0) _listener.Stop();
    }

    public static LoopbackTcpRelay Start(int targetPort, int listenPort = 0)
    {
        if (targetPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(targetPort));
        if (listenPort is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(listenPort));
        var listener = new TcpListener(IPAddress.Loopback, listenPort);
        listener.Server.NoDelay = true;
        listener.Start(4);
        var relay = new LoopbackTcpRelay(listener, targetPort, ((IPEndPoint)listener.LocalEndpoint).Port);
        relay._accept = relay.AcceptLoop(relay._stop.Token);
        return relay;
    }

    private async Task AcceptLoop(CancellationToken token)
    {
        while (IsListening && !token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(token); }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            if (!IsListening) { client.Dispose(); return; }
            Interlocked.Increment(ref _accepted);
            if (Interlocked.Increment(ref _active) > MaxConnections)
            {
                // Never fan out more than the bound RDP client count.
                Interlocked.Decrement(ref _active);
                client.Dispose();
                continue;
            }
            client.NoDelay = true;
            var transfer = Transfer(client, token);
            lock (_sync) _transfers.Add(transfer);
            _ = transfer.ContinueWith(completed =>
            {
                Interlocked.Decrement(ref _active);
                lock (_sync) _transfers.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task Transfer(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            using var target = new TcpClient { NoDelay = true };
            int sourcePort = 0;
            try
            {
                await target.ConnectAsync(IPAddress.Loopback, _targetPort, token);
                sourcePort = ((IPEndPoint)target.Client.LocalEndPoint!).Port;
                Volatile.Write(ref _lastTargetSourcePort, sourcePort);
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
                if (sourcePort != 0) Interlocked.CompareExchange(ref _lastTargetSourcePort, 0, sourcePort);
            }
        }
    }

    private static async Task Copy(NetworkStream from, NetworkStream to, CancellationToken token)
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StopAccepting();
        await _stop.CancelAsync();
        try { await _accept; } catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        Task[] pending;
        lock (_sync) pending = _transfers.ToArray();
        try { await Task.WhenAll(pending); } catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        _stop.Dispose();
    }
}
