using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core.Rendezvous;
using static RelaxDesk.Core.Rendezvous.GuestSignal;

namespace RelaxDesk.Rendezvous;

internal sealed class GuestSignalBroker(DeviceDirectory directory, IConfiguration configuration, AccessPolicies policies)
{
    private sealed class Listener(Wire wire, Task<Accept> response, CancellationToken closed)
    {
        public Wire Wire => wire;
        public Task<Accept> Response => response;
        public CancellationToken Closed => closed;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Window
    {
        private readonly Queue<long> _times = new();
        public bool TryEnter()
        {
            lock (_times)
            {
                long now = Environment.TickCount64;
                while (_times.TryPeek(out long oldest) && now - oldest >= 60_000) _times.Dequeue();
                if (_times.Count >= 6) return false;
                _times.Enqueue(now);
                return true;
            }
        }
    }

    private readonly ConcurrentDictionary<string, Listener> _hosts = new();
    private readonly ConcurrentDictionary<string, byte> _busy = new();
    private readonly Window[] _windows = Enumerable.Range(0, 2048).Select(_ => new Window()).ToArray();
    private readonly SemaphoreSlim _listeners = new(128, 128);
    private readonly SemaphoreSlim _viewers = new(32, 32);
    private readonly SemaphoreSlim[] _sources = Enumerable.Range(0, 1024).Select(_ => new SemaphoreSlim(2, 2)).ToArray();
    private bool Enabled => policies.Guest;

    public bool AcceptsGuest(string id) => Enabled && DeviceDirectoryProtocol.IsDeviceId(id) &&
        _hosts.TryGetValue(id, out var listener) && listener.Ready.Task.IsCompletedSuccessfully &&
        !listener.Claimed.Task.IsCompleted && !listener.Closed.IsCancellationRequested;

    public static void Map(WebApplication app)
    {
        var broker = app.Services.GetRequiredService<GuestSignalBroker>();
        app.MapGet(HostPath, (HttpContext context) => broker.Handle(context, true));
        app.MapGet(ViewerPath, (HttpContext context) => broker.Handle(context, false));
        app.MapGet("/v1/guest-p2p", () => new { enabled = broker.Enabled, protocol = Protocol });
    }

    private async Task Handle(HttpContext context, bool host)
    {
        var lifetime = policies.GuestLifetime;
        if (!Enabled || !context.WebSockets.IsWebSocketRequest ||
            !context.WebSockets.WebSocketRequestedProtocols.Contains(Protocol) ||
            context.Request.Headers.ContainsKey("Origin"))
        {
            context.Response.StatusCode = 404;
            return;
        }

        int source = (context.Connection.RemoteIpAddress?.MapToIPv6().GetHashCode() ?? 0) & 1023;
        var pool = host ? _listeners : _viewers;
        if (!pool.Wait(0)) { context.Response.StatusCode = 429; return; }
        bool held = false;
        try
        {
            if (!host && (!_windows[source].TryEnter() || !(held = _sources[source].Wait(0))))
            {
                context.Response.StatusCode = 429;
                return;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime);
            using var reload = configuration.GetReloadToken().RegisterChangeCallback(_ => deadline.Cancel(), null);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            using var socket = await context.WebSockets.AcceptWebSocketAsync(Protocol);
            var wire = new Wire(socket);
            string nonce = Nonce();
            await wire.Send(nonce, deadline.Token);
            var start = await wire.Read<Start>(deadline.Token);
            ValidateStart(directory.ServerId, host ? "listen" : "start", nonce, start);
            if (host) await Listen(wire, start, deadline);
            else await Pair(wire, new(nonce, start), deadline);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or WebSocketException or
            InvalidDataException or CryptographicException or JsonException or FormatException)
        {
            context.Abort();
        }
        finally
        {
            if (held) _sources[source].Release();
            pool.Release();
        }
    }

    private async Task Listen(Wire wire, Start start, CancellationTokenSource lifetime)
    {
        var id = start.DeviceId;
        if (directory.Lookup(id)?.PublicKey != start.PublicKey) return;
        // Keep a read pending while idle so WebSocket pings and disconnects are processed.
        var listener = new Listener(wire, wire.Read<Accept>(lifetime.Token), lifetime.Token);
        try
        {
            if (!_hosts.TryAdd(id, listener)) return;
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            await wire.Send("listening", lifetime.Token);
            listener.Ready.TrySetResult();
            while (!listener.Claimed.Task.IsCompleted)
            {
                await Task.WhenAny(listener.Claimed.Task, listener.Response, Task.Delay(1000, lifetime.Token));
                lifetime.Token.ThrowIfCancellationRequested();
                if (!listener.Claimed.Task.IsCompleted && listener.Response.IsCompleted) return;
                if (!Enabled || directory.Lookup(id)?.PublicKey != start.PublicKey) return;
            }
            await listener.Finished.Task.WaitAsync(lifetime.Token);
        }
        finally
        {
            _hosts.TryRemove(new KeyValuePair<string, Listener>(id, listener));
            await lifetime.CancelAsync();
            await ((Task)listener.Response).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task Pair(Wire viewer, Offer offer, CancellationTokenSource deadline)
    {
        var request = offer.Request;
        string id = request.DeviceId;
        if (!_windows[1024 + (id.GetHashCode() & 1023)].TryEnter() || !_busy.TryAdd(id, 0)) return;
        try
        {
            if (!_hosts.TryGetValue(id, out var listener) || !listener.Claimed.TrySetResult()) return;
            try
            {
                using var pair = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, listener.Closed);
                deadline.CancelAfter(TimeSpan.FromSeconds(70));
                pair.CancelAfter(TimeSpan.FromSeconds(60));
                var ct = pair.Token;
                await listener.Ready.Task.WaitAsync(ct);
                var host = listener.Wire;
                var server = directory.ServerId;
                var entry = directory.Lookup(id);
                if (entry is null || !Enabled) return;
                await host.Send(offer, ct);
                var accept = await listener.Response.WaitAsync(ct);
                if (accept.PublicKey != entry.PublicKey || accept.Fingerprint != entry.HostFingerprint) return;
                if (accept.TransportCertificate is not { Length: > 0 and <= 2048 }) return;
                Verify(entry.PublicKey, Digest(server, "accept", offer, accept.Fingerprint, accept.TransportCertificate), accept.Proof);
                using var certificate = X509CertificateLoader.LoadCertificate(accept.TransportCertificate);
                if (!certificate.RawData.AsSpan().SequenceEqual(accept.TransportCertificate)) return;
                await viewer.Send(accept, ct);
                byte[] binding = Digest(server, "binding", offer, accept);
                var ready = await viewer.Read<byte[]>(ct);
                Verify(request.PublicKey, Digest(server, "ready", binding), ready);
                await host.Send(ready, ct);
                pair.CancelAfter(TimeSpan.FromSeconds(10));
                var fromViewer = await viewer.Read<Candidates>(ct);
                ValidateCandidates(server, "viewer-ice", request.PublicKey, binding, fromViewer);
                var fromHost = await host.Read<Candidates>(ct);
                ValidateCandidates(server, "host-ice", entry.PublicKey, binding, fromHost);
                if (!Enabled || directory.Lookup(id) != entry) return;
                await host.Send(fromViewer, ct);
                await viewer.Send(fromHost, ct);
            }
            finally { listener.Finished.TrySetResult(); }
        }
        finally { _busy.TryRemove(id, out _); }
    }
}
