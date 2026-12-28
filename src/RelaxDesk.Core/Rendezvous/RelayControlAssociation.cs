using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Core.Rendezvous;

// The two sides of the local TCP connection have opposite views of the same tuple.
// It is only a consistency check after the random capability and OS process checks.
internal static class RelayControlAssociation
{
    internal const byte Prefix = 0x52;
    internal static string Name(string token) => "RelaxDesk.Media." + token;

    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    internal static byte[] Binding(TcpClient socket, bool accepting)
    {
        var local = (IPEndPoint)socket.Client.LocalEndPoint!;
        var remote = (IPEndPoint)socket.Client.RemoteEndPoint!;
        static string Format(IPEndPoint ep) => new IPEndPoint(HostListenAddress.Normalize(ep.Address), ep.Port).ToString();
        string endpoints = accepting ? Format(remote) + "/" + Format(local) : Format(local) + "/" + Format(remote);
        return SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(endpoints));
    }
}

// HostShell owns the WSS grant. The pipe only exposes an approved, single-Control proxy.
internal sealed class RelayControlOwner : IAsyncDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly Task _worker;
    private readonly CancellationTokenSource _stop;
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly int _child;
    private readonly byte[] _binding;
    private readonly Func<Stream, CancellationToken, Task> _serve;

    internal RelayControlOwner(TcpClient local, int child, Func<Stream, CancellationToken, Task> serve, CancellationToken ct)
    {
        _child = child;
        _binding = RelayControlAssociation.Binding(local, accepting: false);
        _serve = serve;
        _pipe = new(RelayControlAssociation.Name(_token), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _worker = Serve();
    }

    internal string Registration => $"RELAY_BIND {Environment.ProcessId} {_token}";

    internal async Task WritePrefix(NetworkStream local, CancellationToken ct)
    {
        byte[] prefix = new byte[33];
        prefix[0] = RelayControlAssociation.Prefix;
        Convert.FromHexString(_token).CopyTo(prefix, 1);
        await local.WriteAsync(prefix, ct);
    }

    private async Task Serve()
    {
        try
        {
            await _pipe.WaitForConnectionAsync(_stop.Token);
            if (!RelayControlAssociation.GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out uint pid) || pid != _child)
                return;
            var binding = new byte[32];
            await _pipe.ReadExactlyAsync(binding, _stop.Token);
            if (!CryptographicOperations.FixedTimeEquals(_binding, binding)) return;
            await _pipe.WriteAsync(new byte[] { 1 }, _stop.Token);
            await _serve(_pipe, _stop.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally { _pipe.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _pipe.Dispose();
        try { await _worker; }
        finally { _stop.Dispose(); }
    }
}

// One instance per child process. Registrations arrive on inherited stdin, never from the network.
internal sealed class RelayControlClaims
{
    private readonly Dictionary<string, (int Parent, long At)> _pending = new(StringComparer.Ordinal);

    internal void Register(string[] command)
    {
        if (command is not ["RELAY_BIND", var parent, var token] || !int.TryParse(parent, out int pid) ||
            pid <= 0 || !DeviceDirectoryProtocol.IsHash(token)) return;
        lock (_pending)
        {
            foreach (var key in _pending.Where(item => Environment.TickCount64 - item.Value.At >= 120000)
                         .Select(item => item.Key).ToArray()) _pending.Remove(key);
            if (_pending.Count < 64) _pending.TryAdd(token, (pid, Environment.TickCount64));
        }
    }

    internal static async Task<string?> ReadPrefix(TcpClient incoming, CancellationToken ct)
    {
        var marker = new byte[1];
        if (await incoming.Client.ReceiveAsync(marker, SocketFlags.Peek, ct) == 0 ||
            marker[0] != RelayControlAssociation.Prefix) return null;
        var peer = HostListenAddress.Normalize(((IPEndPoint)incoming.Client.RemoteEndPoint!).Address);
        var local = HostListenAddress.Normalize(((IPEndPoint)incoming.Client.LocalEndPoint!).Address);
        if (!IPAddress.IsLoopback(peer) && !local.Equals(peer)) return null;
        var bytes = new byte[33];
        await incoming.GetStream().ReadExactlyAsync(bytes, ct);
        return Convert.ToHexString(bytes.AsSpan(1));
    }

    internal async Task<NamedPipeClientStream?> ClaimApproved(string? token, TcpClient incoming, CancellationToken ct)
    {
        if (token is null || !OperatingSystem.IsWindows() || ct.IsCancellationRequested) return null;
        int parent;
        lock (_pending)
        {
            if (!_pending.Remove(token, out var entry) || Environment.TickCount64 - entry.At >= 120000) return null;
            parent = entry.Parent;
        }

        NamedPipeClientStream? pipe = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
            pipe = new(".", RelayControlAssociation.Name(token), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(deadline.Token);
            if (!RelayControlAssociation.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != parent)
                return null;
            await pipe.WriteAsync(RelayControlAssociation.Binding(incoming, accepting: true), deadline.Token);
            var reply = new byte[1];
            await pipe.ReadExactlyAsync(reply, deadline.Token);
            if (reply[0] != 1 || ct.IsCancellationRequested) return null;
            var claimed = pipe;
            pipe = null;
            return claimed;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException or
            UnauthorizedAccessException or ObjectDisposedException or SocketException) { return null; }
        finally { pipe?.Dispose(); }
    }
}
