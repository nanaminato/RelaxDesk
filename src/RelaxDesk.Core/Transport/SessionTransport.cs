using RelaxDesk.Core.Connection;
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
public sealed record SessionStream(Stream Stream, IPAddress? DirectPeerAddress = null)
{
    internal Rendezvous.RelayMediaGrant? MediaGrant { get; init; }
}

public interface ISessionTransport
{
    ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation);
}

internal sealed class DirectTcpSessionTransport(AddressFamilyPreference preference = AddressFamilyPreference.PreferIPv6) : ISessionTransport
{
    internal static readonly DirectTcpSessionTransport Instance = new();
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CandidateDelay = TimeSpan.FromMilliseconds(200);

    public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(ConnectTimeout);
        try
        {
            IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? [literal] :
                await Dns.GetHostAddressesAsync(host, deadline.Token).ConfigureAwait(false);
            addresses = preference.Order(addresses);
            if (addresses.Length == 0)
            {
                if (preference.Strict()) throw new DirectAddressFamilyUnavailableException();
                throw new SocketException((int)SocketError.HostNotFound);
            }
            var families = addresses.GroupBy(address => address.AddressFamily).Select(group => group.ToArray()).ToArray();
            var client = addresses.Length == 1
                ? await Dial(families[0], port, deadline.Token).ConfigureAwait(false)
                : await RaceFamilies(families, port, deadline.Token).ConfigureAwait(false);
            try
            {
                var peer = VerifiedPeer(client, preference);
                return new(client.GetStream(), peer.Address);
            }
            catch { client.Dispose(); throw; }
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("Direct TCP connection timed out", error);
        }
    }

    internal static IPEndPoint VerifiedPeer(TcpClient socket, AddressFamilyPreference preference)
    {
        if (socket.Client.RemoteEndPoint is not IPEndPoint peer || !preference.Allows(peer.Address))
            throw new IOException("Cannot verify the direct TCP peer address family");
        return new(HostListenAddress.Normalize(peer.Address), peer.Port);
    }

    internal static Task<TcpClient> RaceFamilies(IPAddress[][] families, int port, CancellationToken cancellation) =>
        RaceFamilies(families, (addresses, token) => Dial(addresses, port, token), cancellation);

    internal static async Task<T> RaceFamilies<T>(IPAddress[][] families,
        Func<IPAddress[], CancellationToken, Task<T>> dial, CancellationToken cancellation) where T : IDisposable
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Interleave DNS families without letting one unresponsive address block its siblings.
        var candidates = families.SelectMany(group => group.Select((address, index) => (address, index)))
            .OrderBy(item => item.index).Select(item => item.address).Distinct().ToArray();
        var pending = new List<Task<T>>(2);
        int next = 0;
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (next < candidates.Length && pending.Count < 2)
                    pending.Add(dial([candidates[next++]], race.Token));

                Task<T> finished;
                if (pending.Count == 1 && next < candidates.Length)
                {
                    var current = pending[0];
                    if (!current.IsCompleted &&
                        await Task.WhenAny(current, Task.Delay(CandidateDelay, race.Token)).ConfigureAwait(false) != current)
                        continue;
                    finished = current;
                }
                else
                    finished = await Task.WhenAny(pending).ConfigureAwait(false);

                pending.Remove(finished);
                try
                {
                    var winner = await finished.ConfigureAwait(false);
                    if (cancellation.IsCancellationRequested)
                    {
                        winner.Dispose();
                        cancellation.ThrowIfCancellationRequested();
                    }
                    return winner;
                }
                catch (SocketException) when (pending.Count != 0 || next < candidates.Length) { }
            }
        }
        finally
        {
            race.Cancel();
            foreach (var attempt in pending)
            {
                try { (await attempt.ConfigureAwait(false)).Dispose(); }
                catch (Exception error) when (error is SocketException or OperationCanceledException) { }
            }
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
