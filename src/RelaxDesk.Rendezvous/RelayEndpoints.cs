using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Text.Json;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Rendezvous;

internal static class RelayEndpoints
{
    private static readonly Meter Meter = new("RelaxDesk.Relay");
    private static readonly Counter<long> ForwardedBytes = Meter.CreateCounter<long>("relaxdesk.relay.forwarded_bytes", "By");
    private static readonly UpDownCounter<long> ActiveTunnels = Meter.CreateUpDownCounter<long>("relaxdesk.relay.active_tunnels");
    private static readonly Counter<long> ChannelEvents = Meter.CreateCounter<long>("relaxdesk.relay.channel_events");

    private static void RecordEvent(string outcome) => ChannelEvents.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void Map(WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(10) });
        app.MapPost(DeviceRelayProtocol.SessionPath, (DeviceRelayRequest request, DeviceDirectory directory, RelayBroker relay,
            HttpContext context, ViewerAccessStore access, AccessPolicies policies) =>
        {
            var policy = policies.Current;
            if (policy == AccessMode.P2POnly || request.ServerId != directory.ServerId)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (policy != AccessMode.Public &&
                !access.Authorize(context, directory.ServerId, DeviceRelayProtocol.SessionPath, request.DeviceId, request.ViewerKey))
                return Results.Unauthorized();

            return directory.Lookup(request.DeviceId) is not null &&
                relay.StartSession(request.DeviceId, request.ViewerKey, context.Items[typeof(ViewerAccessStore)] as string) is { } token
                ? Results.Ok(new DeviceRelaySession(token, CanCancel: true)) : Results.NotFound();
        });
        app.MapPost(DeviceRelayProtocol.CancelPath, (HttpContext context, RelayBroker relay) =>
        {
            string? token = context.Request.Headers[DeviceRelayProtocol.TokenHeader];
            return token is not null && DeviceDirectoryProtocol.IsHash(token) &&
                relay.CancelSession(token, context.Request.Headers[DeviceRelayProtocol.ProofHeader])
                ? Results.NoContent() : Results.Unauthorized();
        });
        app.MapGet(DeviceRelayProtocol.HostSignalPath, HostSignal);
        app.MapGet(DeviceRelayProtocol.HostStreamPath, HostStream);
        app.MapGet(DeviceRelayProtocol.ViewerPath, Viewer);
    }

    private static async Task HostSignal(HttpContext context, RelayBroker relay)
    {
        string? token = Ticket(context);
        if (token is null || relay.Join(token) is not { } host)
        { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            Task sending = SendOffers();
            Task receiving = socket.ReceiveAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
            await Task.WhenAny(sending, receiving);
            await lifetime.CancelAsync();
            await Task.WhenAll(sending, receiving);

            async Task SendOffers()
            {
                await foreach (var offer in host.Offers.Reader.ReadAllAsync(lifetime.Token))
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(offer).AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
            }
        }
        catch (Exception error) when (IsDisconnect(error)) { }
        finally { relay.Leave(host); }
    }

    private static async Task HostStream(HttpContext context, RelayBroker relay)
    {
        string? token = Ticket(context);
        if (token is null || ChannelKind(context) is not { } kind || relay.ClaimTunnel(token, kind) is not { } tunnel)
        { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }

        try
        {
            if (kind == SessionStreamKind.Control && tunnel.Group.Media is { } media)
                context.Response.Headers[DeviceRelayProtocol.MediaGrantHeader] = media.Host.Grant;
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            tunnel.HostSocket.TrySetResult(socket);
            await tunnel.Done.Task.WaitAsync(context.RequestAborted);
        }
        catch (Exception error) when (IsDisconnect(error)) { tunnel.HostSocket.TrySetCanceled(); }
        finally
        {
            // Host abort can precede cancellation of the Viewer pump. Retire both
            // UDP registrations immediately, even if the other direction is blocked.
            if (kind == SessionStreamKind.Control && tunnel.Group.Media is { } owner)
                relay.FinishTunnel(owner.Session, tunnel);
        }
    }

    private static async Task Viewer(HttpContext context, RelayBroker relay, RelayLimits limits)
    {
        string? token = Ticket(context);
        if (token is null || ChannelKind(context) is not { } kind ||
            !long.TryParse(context.Request.Headers[DeviceRelayProtocol.SequenceHeader].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long sequence))
        {
            RecordEvent("unauthorized");
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (relay.StartTunnel(token, kind, sequence, context.Request.Headers[DeviceRelayProtocol.ProofHeader], out bool atCapacity) is not { } tunnel)
        {
            RecordEvent(atCapacity ? "capacity" : "unauthorized");
            context.Response.StatusCode = atCapacity ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status401Unauthorized;
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, tunnel.Group.Lifetime.Token);
        try
        {
            if (kind == SessionStreamKind.Control && tunnel.Group.Media is { } media)
                context.Response.Headers[DeviceRelayProtocol.MediaGrantHeader] = media.Viewer.Grant;
            using var client = await context.WebSockets.AcceptWebSocketAsync();
            var host = await tunnel.HostSocket.Task.WaitAsync(limits.PairTimeout, lifetime.Token);
            RecordEvent("paired");
            ActiveTunnels.Add(1);
            try { await Copy(client, host, tunnel, relay, limits, lifetime.Token); }
            finally { ActiveTunnels.Add(-1); }
        }
        catch (TimeoutException) { RecordEvent("pair_timeout"); }
        catch (Exception error) when (IsDisconnect(error)) { }
        finally { relay.FinishTunnel(token, tunnel); }
    }

    private static async Task Copy(WebSocket viewer, WebSocket host, RelayBroker.Tunnel tunnel, RelayBroker relay,
        RelayLimits limits, CancellationToken cancellation)
    {
        var kind = tunnel.Kind;
        long bytes = 0;
        long lastIdleReset = Stopwatch.GetTimestamp();
        double idleResetFloorSeconds = Math.Min(limits.Idle.TotalSeconds * 0.25, 1.0);
        using var idle = new CancellationTokenSource(limits.Idle);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation, idle.Token);
        // Record before canceling the WebSocket reads, which can abort the HTTP request.
        using var idleOutcome = idle.Token.Register(() =>
        {
            if (!cancellation.IsCancellationRequested) RecordEvent("idle_timeout");
        });
        var channelTag = new KeyValuePair<string, object?>("channel", kind.ToString());
        Task upstream = Pump(viewer, host, "viewer_to_host");
        Task downstream = Pump(host, viewer, "host_to_viewer");
        await Task.WhenAny(upstream, downstream);
        await lifetime.CancelAsync();
        await Task.WhenAll(upstream, downstream);

        void RefreshIdleTimer()
        {
            long now = Stopwatch.GetTimestamp();
            long previous = Volatile.Read(ref lastIdleReset);
            if (Stopwatch.GetElapsedTime(previous, now).TotalSeconds < idleResetFloorSeconds) return;
            if (Interlocked.CompareExchange(ref lastIdleReset, now, previous) == previous)
                idle.CancelAfter(limits.Idle);
        }

        async Task Pump(WebSocket from, WebSocket to, string direction)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(DeviceRelayProtocol.BufferSize);
            try
            {
                var receiveSlice = buffer.AsMemory(0, DeviceRelayProtocol.BufferSize);
                var directionTag = new KeyValuePair<string, object?>("direction", direction);
                long startedAt = Stopwatch.GetTimestamp();
                double nextSend = 0;
                while (!lifetime.IsCancellationRequested)
                {
                    var result = await from.ReceiveAsync(receiveSlice, lifetime.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.MessageType != WebSocketMessageType.Binary) throw new IOException("Invalid relay frame");
                    if (result.Count == 0) continue;
                    if (kind == SessionStreamKind.Video && limits.Udp is not null)
                    {
                        while (!relay.TrySpendVideo(tunnel.Group, result.Count, udp: false, out var retryAfter))
                        {
                            var delay = retryAfter <= TimeSpan.Zero
                                ? TimeSpan.FromMilliseconds(5)
                                : TimeSpan.FromMilliseconds(Math.Clamp(retryAfter.TotalMilliseconds, 5, 50));
                            await Task.Delay(delay, lifetime.Token);
                        }
                    }
                    long total = kind == SessionStreamKind.Video && limits.Udp is not null
                        ? 0 : Interlocked.Add(ref bytes, result.Count);
                    if (total > limits.ChannelByteLimit)
                    {
                        if (total - result.Count <= limits.ChannelByteLimit) RecordEvent("quota");
                        throw new IOException("Relay channel quota exceeded");
                    }
                    RefreshIdleTimer();
                    double elapsed = Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
                    // Allow a short burst, then pace each direction on its dedicated tunnel.
                    nextSend = Math.Max(elapsed - .05, nextSend) + (double)result.Count / limits.BytesPerSecond;
                    if (nextSend > elapsed) await Task.Delay(TimeSpan.FromSeconds(nextSend - elapsed), lifetime.Token);
                    await to.SendAsync(buffer.AsMemory(0, result.Count), WebSocketMessageType.Binary, true, lifetime.Token);
                    ForwardedBytes.Add(result.Count, channelTag, directionTag);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: false); }
        }
    }

    private static string? Ticket(HttpContext context)
    {
        string? value = context.Request.Headers[DeviceRelayProtocol.TokenHeader];
        return context.WebSockets.IsWebSocketRequest && DeviceDirectoryProtocol.IsHash(value) ? value : null;
    }

    private static SessionStreamKind? ChannelKind(HttpContext context)
    {
        string? value = context.Request.Headers[DeviceRelayProtocol.ChannelHeader];
        return Enum.TryParse<SessionStreamKind>(value, out var kind) && kind.ToString() == value ? kind : null;
    }

    private static bool IsDisconnect(Exception error) =>
        error is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException;
}
