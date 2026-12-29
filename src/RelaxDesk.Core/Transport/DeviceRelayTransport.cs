using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Core.Transport;

public sealed class DeviceRelayTransport : ISessionTransport, IDisposable
{
    public Func<DeviceDirectorySettings, ECDsa>? OpenViewerKey { get; init; }
    internal Action<string>? OpeningStage { get; init; }
    private readonly DeviceRelayTarget _target;
    internal DeviceRelayTarget Target => Volatile.Read(ref _selectedAlias)?.Target ?? _target;
    private DeviceRelayTarget[] _aliases = [];
    private DeviceRelayTransport? _selectedAlias;
    private readonly HttpClient _http;
    private readonly HttpMessageInvoker? _sockets;
    private readonly HttpMessageInvoker? _pinnedSockets;
    private readonly ECDsa _viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly TrafficAccountingCounters? _videoTraffic;
    private readonly TrafficAccountingCounters? _controlTraffic;
    private readonly Func<CancellationToken, Task>? _delayControlWriteForTests;
    private long _sequence;
    private string? _session;

    public DeviceRelayTransport(DeviceRelayTarget target, IReadOnlyList<DeviceRelayTarget>? alternatives = null) :
        this(target, DeviceDirectoryTls.Handler(target.Directory), null)
    {
        if (alternatives is null) return;
        try
        {
            if (alternatives.Count > 15 || alternatives.Any(alias => alias is null || !alias.MatchesFingerprint(target.HostFingerprint)))
                throw new ArgumentException("Directory aliases must share the pinned Host fingerprint", nameof(alternatives));
            _aliases = alternatives.DistinctBy(alias => (alias.Directory.Origin, alias.Directory.ServerId, alias.DeviceId))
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
        _target = target;
        _videoTraffic = measureVideo ? new TrafficAccountingCounters() : null;
        _controlTraffic = measureControl ? new TrafficAccountingCounters() : null;
        _delayControlWriteForTests = delayControlWriteForTests;
        if (sockets is null && target.Directory.CertificateSha256 is not null)
            _pinnedSockets = new HttpMessageInvoker(handler, disposeHandler: false);
        _sockets = sockets ?? _pinnedSockets;
        _http = new(handler);
    }

    public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
    {
        if (Volatile.Read(ref _selectedAlias) is { } selected)
            return await selected.OpenSingle(kind, cancellation).ConfigureAwait(false);
        if (kind != SessionStreamKind.Control || _aliases.Length == 0)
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
        foreach (var alias in _aliases)
        {
            if (budget.IsCancellationRequested) break;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var route = new DeviceRelayTransport(alias) { OpenViewerKey = OpenViewerKey };
            try
            {
                var connection = await route.OpenSingle(kind, deadline.Token).ConfigureAwait(false);
                Volatile.Write(ref _selectedAlias, route);
                return connection;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                lastFailure = error as IOException ?? new IOException("Directory alias connection timed out", error);
            }
            finally
            {
                if (!ReferenceEquals(Volatile.Read(ref _selectedAlias), route)) route.Dispose();
            }
        }
        cancellation.ThrowIfCancellationRequested();
        throw lastFailure ?? new RelayTransportException(RelayFailure.Unavailable);
    }

    private async ValueTask<SessionStream> OpenSingle(SessionStreamKind kind, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        DeviceRelaySession? reservation = null;
        bool opened = false;
        try
        {
            if (kind == SessionStreamKind.Control)
            {
                var origin = _target.Directory.Origin;
                if (DeviceDirectorySettings.Parse(origin.AbsoluteUri, _target.Directory.ServerId.ToString("D")) is null ||
                    !DeviceDirectoryProtocol.IsDeviceId(_target.DeviceId) || !DeviceDirectoryProtocol.IsHash(_target.HostFingerprint))
                    throw new InvalidDataException("Invalid relay target");
                var request = new DeviceRelayRequest(_target.Directory.ServerId, _target.DeviceId, DeviceIdentity.Export(_viewerKey));
                OpeningStage?.Invoke("reservation");
                using var response = await ViewerAccess.Post(_http, origin, request.ServerId, DeviceRelayProtocol.SessionPath,
                    request, request.DeviceId, request.ViewerKey, OpenViewerKey is null ? null : () => OpenViewerKey(_target.Directory),
                    deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) throw new RelayTransportException(RelayFailure.Unavailable);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(4096, deadline.Token).ConfigureAwait(false);
                reservation = await response.Content.ReadFromJsonAsync<DeviceRelaySession>(deadline.Token).ConfigureAwait(false);
                _session = reservation?.Token;
            }
            if (_session is null) throw new IOException("Relay control channel has not been opened");
            OpeningStage?.Invoke("websocket");
            var socket = await DeviceRelayProtocol.Open(_target.Directory.Origin, DeviceRelayProtocol.ViewerPath,
                _session, deadline.Token, kind, _sockets, _viewerKey, Interlocked.Increment(ref _sequence),
                classifyAuthenticationFailure: true).ConfigureAwait(false);
            opened = true;
            var stream = new RelaySocketStream(socket, kind == SessionStreamKind.Control ? _delayControlWriteForTests : null);
            var counters = kind switch
            {
                SessionStreamKind.Video => _videoTraffic,
                SessionStreamKind.Control => _controlTraffic,
                _ => null
            };
            return new(counters is null ? stream : new TrafficAccountingStream(stream, sharedCounters: counters))
            {
                MediaGrant = kind == SessionStreamKind.Control
                    ? DeviceRelayProtocol.ReadMediaGrant(socket, _target.Directory.Origin, _http) : null
            };
        }
        catch (HttpRequestException error) when (DeviceDirectoryClient.IsAuthenticationFailure(error))
        { throw new AuthenticationException("Device relay authentication failed", error); }
        catch (Exception error) when (error is HttpRequestException or WebSocketException)
        { throw new RelayTransportException(RelayFailure.ConnectionFailed, error); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        { throw new RelayTransportException(RelayFailure.Timeout, error); }
        finally
        {
            if (!opened && reservation is { CanCancel: true } && DeviceDirectoryProtocol.IsHash(reservation.Token))
            {
                OpeningStage?.Invoke("release");
                await ReleaseReservation(reservation.Token).ConfigureAwait(false);
            }
        }
    }

    internal long VideoRelayReceivedBytes => _videoTraffic is null ? 0 : Interlocked.Read(ref _videoTraffic.ReadBytes);
    internal ChannelTrafficSnapshot ControlRelayTraffic => _controlTraffic is null ? new(0, 0) :
        new(Interlocked.Read(ref _controlTraffic.ReadBytes), Interlocked.Read(ref _controlTraffic.WrittenBytes));

    private async Task ReleaseReservation(string token)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_target.Directory.Origin, DeviceRelayProtocol.CancelPath));
        request.Headers.Add(DeviceRelayProtocol.TokenHeader, token);
        request.Headers.Add(DeviceRelayProtocol.ProofHeader, DeviceRelayProtocol.SignCancellation(_viewerKey, token));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _selectedAlias, null)?.Dispose();
        _viewerKey.Dispose();
        _pinnedSockets?.Dispose();
        _http.Dispose();
    }
}
