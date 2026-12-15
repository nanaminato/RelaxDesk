using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Transport;
using static RelaxDesk.Core.Rendezvous.GuestSignal;

namespace RelaxDesk.Core.Rendezvous;

public sealed record GuestBinding(string ViewerKey, string HostFingerprint, byte[] Transcript, byte[] TransportCertificate);

public static class GuestSignalClient
{
    // Callers own the ICE agent for the entire direct session, not just signaling.
    public static Task<GuestBinding> Connect(DeviceRelayTarget target, ECDsa ephemeral, IIceVideoPath ice,
        CancellationToken cancellation) =>
        Exchange(target, ephemeral, ice, null, null, null, cancellation);

    public static Task<GuestBinding> Listen(DeviceRelayTarget target, ECDsa identity, IIceVideoPath ice,
        byte[] transportCertificate, Func<CancellationToken, Task<bool>> consent, CancellationToken cancellation) =>
        Exchange(target, identity, ice, consent ?? throw new ArgumentNullException(nameof(consent)), null, null, cancellation, transportCertificate);

    internal static async Task<GuestBinding> Exchange(DeviceRelayTarget target, ECDsa key, IIceVideoPath ice,
        Func<CancellationToken, Task<bool>>? consent, Action? listening, HttpMessageInvoker? invoker, CancellationToken cancellation,
        byte[]? certificate = null)
    {
        bool host = consent is not null;
        var settings = target.Directory;
        if (settings.Origin.Scheme != Uri.UriSchemeHttps || settings.ServerId == Guid.Empty ||
            !DeviceDirectoryProtocol.IsDeviceId(target.DeviceId) || !DeviceDirectoryProtocol.IsHash(target.HostFingerprint))
            throw new AuthenticationException("Guest direct requires a trusted Host fingerprint");
        var server = settings.ServerId;
        var uri = new UriBuilder(settings.Origin) { Scheme = "wss", Port = settings.Origin.Port,
            Path = host ? HostPath : ViewerPath, Query = "", Fragment = "" }.Uri;
        using var handler = invoker is null ? new HttpMessageInvoker(DeviceDirectoryTls.Handler(settings)) : null;
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(GuestSignal.Protocol);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await socket.ConnectAsync(uri, invoker ?? handler, ct).ConfigureAwait(false);
        var wire = new GuestSignal.Wire(socket);
        var nonce = await wire.Read<string>(ct).ConfigureAwait(false);
        if (!DeviceDirectoryProtocol.IsHash(nonce) || socket.SubProtocol != GuestSignal.Protocol)
            throw new AuthenticationException("Invalid guest challenge");
        string id = target.DeviceId, publicKey = DeviceIdentity.Export(key);
        var start = new Start(id, publicKey, Sign(key, Digest(server, host ? "listen" : "start", nonce, id, publicKey)));
        await wire.Send(start, ct).ConfigureAwait(false);
        Offer offer;
        Accept accept;
        if (host)
        {
            if (await wire.Read<string>(ct).ConfigureAwait(false) != "listening") throw new IOException("Host registration rejected");
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            listening?.Invoke();
            offer = await wire.Read<Offer>(ct).ConfigureAwait(false);
            deadline.CancelAfter(TimeSpan.FromSeconds(70));
            if (offer.Request?.DeviceId != id) throw new InvalidDataException("Wrong guest target");
            ValidateStart(server, "start", offer.Nonce, offer.Request);
            if (!await consent!(ct).WaitAsync(ct).ConfigureAwait(false)) throw new AuthenticationException("Guest declined");
            if (certificate is not { Length: > 0 and <= 2048 }) throw new InvalidDataException("Invalid transport certificate");
            accept = new(publicKey, target.HostFingerprint, certificate,
                Sign(key, Digest(server, "accept", offer, target.HostFingerprint, certificate)));
            await wire.Send(accept, ct).ConfigureAwait(false);
        }
        else
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(70));
            offer = new(nonce, start);
            accept = await wire.Read<Accept>(ct).ConfigureAwait(false);
            if (!target.MatchesFingerprint(accept.Fingerprint)) throw new AuthenticationException("Host fingerprint changed");
            if (accept.TransportCertificate is not { Length: > 0 and <= 2048 }) throw new InvalidDataException("Invalid transport certificate");
            Verify(accept.PublicKey, Digest(server, "accept", offer, accept.Fingerprint, accept.TransportCertificate), accept.Proof);
        }
        byte[] binding = Digest(server, "binding", offer, accept);
        byte[] ready = Digest(server, "ready", binding);
        if (host) Verify(offer.Request.PublicKey, ready, await wire.Read<byte[]>(ct).ConfigureAwait(false));
        else await wire.Send(Sign(key, ready), ct).ConfigureAwait(false);

        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var description = await IceVideoProtocol.GatherRecoveryDescription(ice, ct).ConfigureAwait(false);
        string? local = description is null ? null : PublicDescription(description);
        if (local is null) throw new IOException("No public ICE candidates");
        var outgoing = new Candidates(local, Sign(key, Digest(server, host ? "host-ice" : "viewer-ice", binding, local)));
        await wire.Send(outgoing, ct).ConfigureAwait(false);
        var incoming = await wire.Read<Candidates>(ct).ConfigureAwait(false);
        ValidateCandidates(server, host ? "viewer-ice" : "host-ice",
            host ? offer.Request.PublicKey : accept.PublicKey, binding, incoming);
        socket.Dispose();
        if (!await ice.Nominate(incoming.Description, ct).ConfigureAwait(false))
            throw new IOException("Guest direct nomination failed");
        return new(offer.Request.PublicKey, accept.Fingerprint,
            Digest(server, "direct", binding, host ? incoming : outgoing, host ? outgoing : incoming), accept.TransportCertificate);
    }
}
