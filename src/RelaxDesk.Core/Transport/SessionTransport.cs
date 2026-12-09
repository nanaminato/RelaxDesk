using System.Net;
using System.Net.Sockets;

namespace RelaxDesk.Core.Transport;

public enum SessionStreamKind
{
    Control,
    Video,
    File,
    Clipboard,
    ClipboardPull,
    Audio,
    ClipboardRecovery,
    Microphone,
    AudioRecovery,
    FileRecovery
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
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan AlternateFamilyDelay = TimeSpan.FromMilliseconds(200);

    public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(ConnectTimeout);
        try
        {
            IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? [literal] :
                await Dns.GetHostAddressesAsync(host, deadline.Token).ConfigureAwait(false);
            if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
            var families = addresses.GroupBy(address => address.AddressFamily).Select(group => group.ToArray()).ToArray();
            var client = families.Length == 1
                ? await Dial(families[0], port, deadline.Token).ConfigureAwait(false)
                : await RaceFamilies(families, port, deadline.Token).ConfigureAwait(false);
            var address = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return new(client.GetStream(), address);
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("Direct TCP connection timed out", error);
        }
    }

    internal static Task<TcpClient> RaceFamilies(IPAddress[][] families, int port, CancellationToken cancellation) =>
        RaceFamilies(families, (addresses, token) => Dial(addresses, port, token), cancellation);

    internal static async Task<T> RaceFamilies<T>(IPAddress[][] families,
        Func<IPAddress[], CancellationToken, Task<T>> dial, CancellationToken cancellation) where T : IDisposable
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var primary = dial(families[0], race.Token);
        var alternate = DialAlternate();
        var first = await Task.WhenAny(primary, alternate).ConfigureAwait(false);
        var second = first == primary ? alternate : primary;
        Task<T>? retained = null;
        try
        {
            T client;
            var selected = first;
            try { client = await first.ConfigureAwait(false); }
            catch (SocketException)
            {
                selected = second;
                client = await second.ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
            retained = selected;
            return client;
        }
        finally
        {
            race.Cancel();
            if (retained != primary) await DisposeAttempt(primary).ConfigureAwait(false);
            if (retained != alternate) await DisposeAttempt(alternate).ConfigureAwait(false);
        }

        async Task<T> DialAlternate()
        {
            await Task.WhenAny(primary, Task.Delay(AlternateFamilyDelay, race.Token)).ConfigureAwait(false);
            if (primary.IsCompletedSuccessfully)
                await Task.Delay(Timeout.InfiniteTimeSpan, race.Token).ConfigureAwait(false);
            race.Token.ThrowIfCancellationRequested();
            return await dial(families[1], race.Token).ConfigureAwait(false);
        }

        static async Task DisposeAttempt(Task<T> attempt)
        {
            try { (await attempt.ConfigureAwait(false)).Dispose(); }
            catch (Exception error) when (error is SocketException or OperationCanceledException) { }
        }
    }

    private static async Task<TcpClient> Dial(IPAddress[] addresses, int port, CancellationToken cancellation)
    {
        SocketException? lastFailure = null;
        foreach (var address in addresses)
        {
            cancellation.ThrowIfCancellationRequested();
            var client = new TcpClient(address.AddressFamily) { NoDelay = true };
            try
            {
                await client.ConnectAsync(address, port, cancellation).ConfigureAwait(false);
                return client;
            }
            catch (SocketException error) { client.Dispose(); lastFailure = error; }
            catch { client.Dispose(); throw; }
        }
        throw lastFailure ?? new SocketException((int)SocketError.HostUnreachable);
    }
}
