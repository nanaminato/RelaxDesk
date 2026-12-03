using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Authentication;

namespace RelaxDesk.Core;

public sealed class DeviceRelayTransport : ISessionTransport, IDisposable
{
    readonly DeviceRelayTarget target;
    internal DeviceRelayTarget Target => Volatile.Read(ref selectedAlias)?.Target ?? target;
    DeviceRelayTarget[] aliases = [];
    DeviceRelayTransport? selectedAlias;
    readonly HttpClient http;
    readonly HttpMessageInvoker? sockets;
    readonly HttpMessageInvoker? pinnedSockets;
    readonly ECDsa viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly TrafficAccountingCounters? videoTraffic;
    readonly TrafficAccountingCounters? controlTraffic;
    readonly Func<CancellationToken, Task>? delayControlWriteForTests;
    long sequence;
    string? session;

    public DeviceRelayTransport(DeviceRelayTarget target, IReadOnlyList<DeviceRelayTarget>? alternatives = null) :
        this(target, DeviceDirectoryTls.Handler(target.Directory), null)
    {
        if (alternatives is null) return;
        try
        {
            if (alternatives.Count > 15 || alternatives.Any(alias => alias is null || !alias.MatchesFingerprint(target.HostFingerprint)))
                throw new ArgumentException("Directory aliases must share the pinned Host fingerprint", nameof(alternatives));
            aliases = alternatives.DistinctBy(alias => (alias.Directory.Origin, alias.Directory.ServerId, alias.DeviceId))
                .Where(alias => (alias.Directory.Origin, alias.Directory.ServerId, alias.DeviceId) !=
                    (target.Directory.Origin, target.Directory.ServerId, target.DeviceId)).ToArray();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal DeviceRelayTransport(DeviceRelayTarget target, HttpMessageHandler handler, HttpMessageInvoker? sockets,
        bool measureVideo = false, bool measureControl = false, Func<CancellationToken, Task>? delayControlWriteForTests = null)
    {
        this.target = target;
        videoTraffic = measureVideo ? new TrafficAccountingCounters() : null;
        controlTraffic = measureControl ? new TrafficAccountingCounters() : null;
        this.delayControlWriteForTests = delayControlWriteForTests;
        if (sockets is null && target.Directory.CertificateSha256 is not null)
            pinnedSockets = new HttpMessageInvoker(handler, disposeHandler: false);
        this.sockets = sockets ?? pinnedSockets;
        http = new(handler);
    }

    public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
    {
        if (Volatile.Read(ref selectedAlias) is { } selected)
            return await selected.OpenSingle(kind, cancellation).ConfigureAwait(false);
        if (kind != SessionStreamKind.Control || aliases.Length == 0)
            return await OpenSingle(kind, cancellation).ConfigureAwait(false);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        using (var primary = CancellationTokenSource.CreateLinkedTokenSource(budget.Token))
        {
            primary.CancelAfter(TimeSpan.FromSeconds(3));
            try { return await OpenSingle(kind, primary.Token).ConfigureAwait(false); }
            catch (Exception error) when (!budget.IsCancellationRequested && error is IOException or OperationCanceledException) { }
        }

        IOException? lastFailure = null;
        foreach (var alias in aliases)
        {
            if (budget.IsCancellationRequested) break;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var route = new DeviceRelayTransport(alias);
            try
            {
                var connection = await route.OpenSingle(kind, deadline.Token).ConfigureAwait(false);
                Volatile.Write(ref selectedAlias, route);
                return connection;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                lastFailure = error as IOException ?? new IOException("Directory alias connection timed out", error);
            }
            finally
            {
                if (!ReferenceEquals(Volatile.Read(ref selectedAlias), route)) route.Dispose();
            }
        }
        cancellation.ThrowIfCancellationRequested();
        throw lastFailure ?? new IOException("No directory alias was reachable");
    }

    async ValueTask<SessionStream> OpenSingle(SessionStreamKind kind, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        DeviceRelaySession? reservation = null;
        bool opened = false;
        try
        {
            if (kind == SessionStreamKind.Control)
            {
                var origin = target.Directory.Origin;
                if (DeviceDirectorySettings.Parse(origin.AbsoluteUri, target.Directory.ServerId.ToString("D")) is null ||
                    !DeviceDirectoryProtocol.IsDeviceId(target.DeviceId) || !DeviceDirectoryProtocol.IsHash(target.HostFingerprint))
                    throw new InvalidDataException("Invalid relay target");
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, DeviceRelayProtocol.SessionPath))
                {
                    Content = JsonContent.Create(new DeviceRelayRequest(target.Directory.ServerId, target.DeviceId, DeviceIdentity.Export(viewerKey)))
                };
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) throw new IOException("Device relay is unavailable");
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(4096, deadline.Token).ConfigureAwait(false);
                reservation = await response.Content.ReadFromJsonAsync<DeviceRelaySession>(deadline.Token).ConfigureAwait(false);
                session = reservation?.Token;
            }
            if (session is null) throw new IOException("Relay control channel has not been opened");
            var socket = await DeviceRelayProtocol.Open(target.Directory.Origin, DeviceRelayProtocol.ViewerPath,
                session, deadline.Token, kind, sockets, viewerKey, Interlocked.Increment(ref sequence),
                classifyAuthenticationFailure: true).ConfigureAwait(false);
            opened = true;
            var stream = new RelaySocketStream(socket, kind == SessionStreamKind.Control ? delayControlWriteForTests : null);
            var counters = kind switch
            {
                SessionStreamKind.Video => videoTraffic,
                SessionStreamKind.Control => controlTraffic,
                _ => null
            };
            return new(counters is null ? stream : new TrafficAccountingStream(stream, sharedCounters: counters));
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError ||
            error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { throw new AuthenticationException("Device relay authentication failed", error); }
        catch (Exception error) when (error is HttpRequestException or WebSocketException)
        { throw new IOException("Device relay connection failed", error); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        { throw new IOException("Device relay connection timed out", error); }
        finally
        {
            if (!opened && reservation is { CanCancel: true } && DeviceDirectoryProtocol.IsHash(reservation.Token))
                await ReleaseReservation(reservation.Token).ConfigureAwait(false);
        }
    }

    internal long VideoRelayReceivedBytes => videoTraffic is null ? 0 : Interlocked.Read(ref videoTraffic.ReadBytes);
    internal ChannelTrafficSnapshot ControlRelayTraffic => controlTraffic is null ? new(0, 0) :
        new(Interlocked.Read(ref controlTraffic.ReadBytes), Interlocked.Read(ref controlTraffic.WrittenBytes));

    async Task ReleaseReservation(string token)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target.Directory.Origin, DeviceRelayProtocol.CancelPath));
        request.Headers.Add(DeviceRelayProtocol.TokenHeader, token);
        request.Headers.Add(DeviceRelayProtocol.ProofHeader, DeviceRelayProtocol.SignCancellation(viewerKey, token));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref selectedAlias, null)?.Dispose();
        viewerKey.Dispose();
        pinnedSockets?.Dispose();
        http.Dispose();
    }
}
