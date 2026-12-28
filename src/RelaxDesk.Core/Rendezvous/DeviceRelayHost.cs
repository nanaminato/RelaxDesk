using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Core.Rendezvous;

public static class DeviceRelayHost
{
    public static Task Run(DeviceDirectoryClient directory, DeviceDirectorySettings settings, IPEndPoint listener,
        Func<ECDsa> openKey, CancellationToken cancellation) =>
        Run(directory, settings, listener, openKey, cancellation, null);

    internal static async Task Run(DeviceDirectoryClient directory, DeviceDirectorySettings settings, IPEndPoint listener,
        Func<ECDsa> openKey, CancellationToken cancellation, HttpMessageInvoker? sockets,
        Func<CancellationToken, Task>? delayControlWriteForTests = null, RelayHostProcess? process = null)
    {
        using var configuredSockets = sockets is null
            ? new HttpMessageInvoker(DeviceDirectoryTls.Handler(settings)) : null;
        sockets ??= configuredSockets;
        IPAddress address = listener.Address.Equals(IPAddress.Any) ? IPAddress.Loopback :
            listener.Address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : listener.Address;
        var target = new IPEndPoint(address, listener.Port);
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    using var openDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    openDeadline.CancelAfter(TimeSpan.FromSeconds(25));
                    using var key = openKey();
                    var authorization = await directory.AuthorizeRelayHost(key, openDeadline.Token).ConfigureAwait(false);
                    if (authorization?.RelayToken is { } token)
                    {
                        using var signal = await DeviceRelayProtocol.Open(settings.Origin, DeviceRelayProtocol.HostSignalPath,
                            token, openDeadline.Token, invoker: sockets).ConfigureAwait(false);
                        await Serve(signal, settings.Origin, target, cancellation, sockets, delayControlWriteForTests, process).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested &&
                    error is (HttpRequestException or WebSocketException or IOException or InvalidDataException or
                        CryptographicException or AuthenticationException or JsonException or OperationCanceledException))
                { }
                await Task.Delay(TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private static async Task Serve(WebSocket signal, Uri origin, IPEndPoint target, CancellationToken cancellation, HttpMessageInvoker? sockets,
        Func<CancellationToken, Task>? delayControlWriteForTests, RelayHostProcess? process)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var workers = new List<Task>();
        var buffer = new byte[1024];
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                int length = 0;
                ValueWebSocketReceiveResult message;
                do
                {
                    if (length == buffer.Length) throw new InvalidDataException("Relay offer exceeds size bound");
                    message = await signal.ReceiveAsync(buffer.AsMemory(length), lifetime.Token).ConfigureAwait(false);
                    if (message.MessageType == WebSocketMessageType.Close) return;
                    if (message.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Invalid relay offer frame");
                    length += message.Count;
                } while (!message.EndOfMessage);
                var offer = JsonSerializer.Deserialize<DeviceRelayOffer>(buffer.AsSpan(0, length));
                if (offer is null || !Enum.IsDefined(offer.Kind) || !DeviceDirectoryProtocol.IsHash(offer.Ticket))
                    throw new InvalidDataException("Invalid relay offer");
                workers.RemoveAll(task => task.IsCompletedSuccessfully);
                if (workers.Count < 32)
                    workers.Add(Attach(origin, target, offer, lifetime.Token, sockets, delayControlWriteForTests, process));
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private static async Task Attach(Uri origin, IPEndPoint target, DeviceRelayOffer offer, CancellationToken cancellation, HttpMessageInvoker? sockets,
        Func<CancellationToken, Task>? delayControlWriteForTests, RelayHostProcess? process)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            opening.CancelAfter(TimeSpan.FromSeconds(10));
            using var tcp = new TcpClient(target.AddressFamily) { NoDelay = true };
            await tcp.ConnectAsync(target, opening.Token).ConfigureAwait(false);
            using var outer = await DeviceRelayProtocol.Open(origin, DeviceRelayProtocol.HostStreamPath,
                offer.Ticket, opening.Token, offer.Kind, sockets).ConfigureAwait(false);
            using var relay = new RelaySocketStream(outer, offer.Kind == SessionStreamKind.Control ? delayControlWriteForTests : null);
            var local = tcp.GetStream();
            await using var owner = offer.Kind == SessionStreamKind.Control && process is not null &&
                DeviceRelayProtocol.ReadMediaGrant(outer, origin, sockets!) is { } grant
                ? await process.Attach(tcp, grant, lifetime.Token, opening.Token) : null;
            Task toHost = relay.CopyToAsync(local, DeviceRelayProtocol.BufferSize, lifetime.Token);
            Task toRemote = local.CopyToAsync(relay, DeviceRelayProtocol.BufferSize, lifetime.Token);
            await Task.WhenAny(toHost, toRemote).ConfigureAwait(false);
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(toHost, toRemote).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or WebSocketException or OperationCanceledException)
        { }
    }
}
