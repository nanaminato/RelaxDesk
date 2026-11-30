using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Core;

public enum SessionStreamKind
{
    Control,
    Video,
    File,
    Clipboard,
    ClipboardPull,
    Audio,
    ClipboardRecovery
}

/// <summary>A reliable stream prior to the end-to-end Host TLS handshake.</summary>
/// <param name="Stream">Owned by the session once returned.</param>
/// <param name="DirectPeerAddress">
/// The Host address eligible for UDP probing. Leave null when the stream is relayed.
/// </param>
public sealed record SessionStream(Stream Stream, IPAddress? DirectPeerAddress = null);

public interface ISessionTransport
{
    ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation);
}

internal sealed class DirectTcpSessionTransport : ISessionTransport
{
    internal static readonly DirectTcpSessionTransport Instance = new();
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);

    public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
    {
        var client = new TcpClient { NoDelay = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(ConnectTimeout);
        try
        {
            await client.ConnectAsync(host, port, deadline.Token);
            var address = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return new(client.GetStream(), address);
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            client.Dispose();
            throw new IOException("Direct TCP connection timed out", error);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
