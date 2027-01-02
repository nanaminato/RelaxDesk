using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Core.Rendezvous;

public sealed class ServerIdentityChangedException() : AuthenticationException("Unexpected directory server ID");

public sealed class DeviceDirectoryClient : IDisposable
{
    public Func<ECDsa>? OpenViewerKey { get; init; }

    public static async Task<bool> RequiresDirect(DeviceDirectorySettings settings,
        Func<DeviceDirectorySettings, ECDsa> openKey, CancellationToken ct)
    {
        using var client = new DeviceDirectoryClient(settings) { OpenViewerKey = () => openKey(settings) };
        return await client.RequiresDirect(ct).ConfigureAwait(false);
    }

    internal async Task<bool> RequiresDirect(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var response = await ViewerAccess.Post(_http, _server, _expectedServerId, ViewerAccess.RoutePath,
                new { }, "", "", OpenViewerKey, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(1024, deadline.Token).ConfigureAwait(false);
            var route = await response.Content.ReadFromJsonAsync<ViewerRoute>(deadline.Token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Missing server route");
            VerifyServer(route.ServerId);
            return route.DirectOnly;
        }
        // Keep normal cached direct paths and aliases available when the primary directory is offline.
        catch (HttpRequestException error) when (error.StatusCode is null && !IsAuthenticationFailure(error)) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    public async Task<bool> RequestApproval(Action<ApprovalResult> show, CancellationToken ct)
    {
        var result = await Approval("start", "", ct);
        if (result.Status != "pending") return result.Status == "approved";
        try
        {
            ct.ThrowIfCancellationRequested();
            show(result);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            while (result.Status == "pending")
            {
                await Task.Delay(TimeSpan.FromSeconds(5), deadline.Token);
                result = await Approval("poll", result.Code, deadline.Token);
            }
            return result.Status == "approved";
        }
        finally
        {
            if (result.Status == "pending")
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ((Task)Approval("cancel", result.Code, cleanup.Token)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    public async Task<ApprovalResult> Approval(string action, string code, CancellationToken ct)
    {
        if (OpenViewerKey is null) throw new AuthenticationException("Viewer key required");
        using var response = await ViewerAccess.Post(_http, _server, _expectedServerId, ViewerAccess.ApprovalPath,
            new ViewerApproval(action, code), action, code, OpenViewerKey, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024, ct).ConfigureAwait(false);
        var result = await response.Content.ReadFromJsonAsync<ApprovalResult>(ct).ConfigureAwait(false);
        using var key = OpenViewerKey();
        if (result is null || result.Fingerprint != ViewerAccess.Hash(DeviceIdentity.Export(key)) ||
            result.Code is not { Length: 8 } || !result.Code.All(char.IsAsciiHexDigit))
            throw new AuthenticationException("Unexpected approval response");
        return result;
    }

    public async Task<ViewerAccessState> Status(CancellationToken ct)
    {
        using var response = await ViewerAccess.Post(_http, _server, _expectedServerId, ViewerAccess.StatusPath,
            new { }, "", "", OpenViewerKey, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024, ct).ConfigureAwait(false);
        var result = await response.Content.ReadFromJsonAsync<ViewerStatusResult>(ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing Viewer status");
        VerifyServer(result.ServerId);
        return result.State switch
        {
            "active" => ViewerAccessState.Active,
            "inactive" => ViewerAccessState.Inactive,
            "revoked" => ViewerAccessState.Revoked,
            _ => throw new InvalidDataException("Invalid Viewer status")
        };
    }

    public async Task Redeem(string code, CancellationToken ct)
    {
        code = code.Trim().ToUpperInvariant();
        if (code.Length != 32 || !code.All(char.IsAsciiHexDigit) || OpenViewerKey is null)
            throw new AuthenticationException("Invalid Viewer invitation");
        using var response = await ViewerAccess.Post(_http, _server, _expectedServerId, ViewerAccess.RedeemPath,
            new ViewerRedemption(code), ViewerAccess.Hash(code), "", OpenViewerKey, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NoContent) throw new AuthenticationException("Viewer invitation rejected");
    }
    public static bool IsAuthenticationFailure(HttpRequestException error) =>
        error.HttpRequestError == HttpRequestError.SecureConnectionError ||
        error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private readonly Uri _server;
    private readonly Guid _expectedServerId;
    public DirectoryDelegation? SignInDelegation { get; init; }
    // Only a publishing client sets this, after the server echoes the registered pin.
    internal volatile string? PublishedFingerprint;
    private readonly HttpClient _http;

    public DeviceDirectoryClient(DeviceDirectorySettings settings) :
        this(settings.Origin, settings.ServerId, DeviceDirectoryTls.Handler(settings))
    { }

    public async Task<bool> SupportsSignInRelay(CancellationToken token)
    {
        var info = await Send<DeviceDirectoryServer>("v1/directory", null, null, token);
        VerifyServer(info!.ServerId);
        return info.SignInRelay;
    }

    public static async Task<DeviceDirectorySettings?> Discover(Uri origin, bool useProxy,
        Func<Uri, DirectoryCertificate, CancellationToken, Task<bool>> confirm, CancellationToken cancellation)
    {
        if (!origin.IsAbsoluteUri || DeviceDirectorySettings.ParseOrigin(origin.AbsoluteUri) is null)
            throw new ArgumentException("An HTTPS origin is required", nameof(origin));
        DirectoryCertificate? candidate = null;
        async Task<DeviceDirectorySettings> Read(string? pin)
        {
            using var client = new HttpClient(DeviceDirectoryTls.Handler(useProxy, pin,
                pin is null ? certificate => candidate = certificate : null)) { Timeout = TimeSpan.FromSeconds(10) };
            using var response = await client.GetAsync(new Uri(origin, "/v1/directory"),
                HttpCompletionOption.ResponseHeadersRead, cancellation);
            response.EnsureSuccessStatusCode();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await response.Content.LoadIntoBufferAsync(4096, deadline.Token);
            var result = await response.Content.ReadFromJsonAsync<DeviceDirectoryServer>(deadline.Token);
            if (result is null || result.ServerId == Guid.Empty) throw new InvalidDataException("Missing server ID");
            return new(origin, result.ServerId, pin) { UseSystemProxy = useProxy };
        }
        try { return await Read(null); }
        catch (HttpRequestException) when (candidate is not null && !cancellation.IsCancellationRequested)
        {
            if (!await confirm(origin, candidate, cancellation)) return null;
            cancellation.ThrowIfCancellationRequested();
            return await Read(candidate.Sha256);
        }
    }

    public static async Task<DirectoryCertificate?> VerifyEndpoint(DeviceDirectorySettings settings, CancellationToken cancellation)
    {
        DirectoryCertificate? candidate = null;
        using var client = new DeviceDirectoryClient(settings.Origin, settings.ServerId,
            DeviceDirectoryTls.Handler(settings, certificate => candidate = certificate));
        try
        {
            var result = await client.Send<DeviceDirectoryServer>("v1/directory", null, null, cancellation).ConfigureAwait(false);
            client.VerifyServer(result!.ServerId);
            return null;
        }
        catch (HttpRequestException) when (candidate is not null && !cancellation.IsCancellationRequested)
        { return candidate; }
    }

    public DeviceDirectoryClient(Uri server, Guid expectedServerId) :
        this(server, expectedServerId, new SocketsHttpHandler { AllowAutoRedirect = false })
    {
    }

    internal DeviceDirectoryClient(Uri server, Guid expectedServerId, HttpMessageHandler handler)
    {
        if (!server.IsAbsoluteUri || server.Scheme != Uri.UriSchemeHttps ||
            server.UserInfo.Length != 0 || server.AbsolutePath != "/" || server.Query.Length != 0 || server.Fragment.Length != 0 ||
            expectedServerId == Guid.Empty)
        {
            handler.Dispose();
            throw new ArgumentException("An HTTPS origin and a directory server ID are required");
        }

        _server = server;
        _expectedServerId = expectedServerId;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public Task<DeviceDirectoryRegistration?> Register(ECDsa key, string hostFingerprint, CancellationToken cancellation) =>
        Prove(key, new(DeviceDirectoryOperation.Register, DeviceIdentity.Export(key), hostFingerprint), cancellation);

    public Task<DeviceDirectoryRegistration?> Heartbeat(ECDsa key, CancellationToken cancellation) =>
        Prove(key, new(DeviceDirectoryOperation.Heartbeat, DeviceIdentity.Export(key), PublishedFingerprint), cancellation);

    public Task<DeviceDirectoryRegistration?> Revoke(ECDsa key, CancellationToken cancellation) =>
        Prove(key, new(DeviceDirectoryOperation.Revoke, DeviceIdentity.Export(key)), cancellation);

    internal Task<DeviceDirectoryRegistration?> AuthorizeRelayHost(ECDsa key, CancellationToken cancellation) =>
        Prove(key, new(DeviceDirectoryOperation.RelayHost, DeviceIdentity.Export(key), PublishedFingerprint), cancellation);

    public async Task<DeviceDirectoryEntry?> Lookup(string deviceId, CancellationToken cancellation)
    {
        if (!DeviceDirectoryProtocol.IsDeviceId(deviceId)) throw new ArgumentException("Invalid device ID", nameof(deviceId));
        using var response = await ViewerAccess.Post(_http, _server, _expectedServerId, ViewerAccess.LookupPath,
            new DeviceDirectoryLookup(deviceId), deviceId, "", OpenViewerKey, cancellation);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4096, cancellation);
        var result = await response.Content.ReadFromJsonAsync<DeviceDirectoryLookupResult>(cancellation)
            ?? throw new InvalidDataException("Missing directory result");
        VerifyServer(result!.ServerId);
        var entry = result.Entry;
        if (entry is null) return null;
        if (entry.DeviceId != deviceId || !DeviceDirectoryProtocol.IsHash(entry.HostFingerprint) ||
            string.IsNullOrEmpty(entry.PublicKey)) throw new InvalidDataException("Invalid directory lookup response");
        using var key = DeviceIdentity.Import(entry.PublicKey);
        return entry;
    }

    private async Task<DeviceDirectoryRegistration?> Prove(ECDsa key, DeviceDirectoryChallengeRequest request, CancellationToken cancellation)
    {
        if (SignInDelegation is { } grant)
        {
            if (grant.Agent != request.PublicKey || request.Operation == DeviceDirectoryOperation.Revoke ||
                request.Operation == DeviceDirectoryOperation.Register && request.HostFingerprint != grant.Pin)
                throw new AuthenticationException("Invalid sign-in relay operation");
            if (request.Operation == DeviceDirectoryOperation.Register)
                request = new(DeviceDirectoryOperation.Heartbeat, grant.Owner);
            else request = request with { PublicKey = grant.Owner };
        }
        if (!DeviceDirectoryProtocol.IsChallengeRequest(request)) throw new ArgumentException("Invalid directory proof input");
        var challenge = await Send<DeviceDirectoryChallenge>("v1/directory/challenge", request, null, cancellation);
        VerifyServer(challenge!.ServerId);
        var proof = new DeviceDirectoryProof(challenge.Nonce, DeviceDirectoryProtocol.Sign(key, challenge, request), SignInDelegation);
        var registration = await Send<DeviceDirectoryRegistration>("v1/directory/proof", proof, HttpStatusCode.Unauthorized, cancellation);
        if (registration is not null && !DeviceDirectoryProtocol.IsDeviceId(registration.DeviceId))
            throw new InvalidDataException("Invalid directory registration response");
        if (registration?.HostFingerprint is { } reported &&
            (!DeviceDirectoryProtocol.IsHash(reported) || request.HostFingerprint is { } expected && reported != expected))
            throw new AuthenticationException("Directory returned a different Host certificate");
        return registration;
    }

    private void VerifyServer(Guid serverId)
    {
        if (serverId != _expectedServerId) throw new ServerIdentityChangedException();
    }

    private async Task<T?> Send<T>(string path, object? payload, HttpStatusCode? missing, CancellationToken cancellation) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, new Uri(_server, path));
        if (payload is not null) request.Content = JsonContent.Create(payload);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == missing) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4096, deadline.Token);
        return await response.Content.ReadFromJsonAsync<T>(deadline.Token) ??
            throw new InvalidDataException("Missing directory result");
    }

    public void Dispose() => _http.Dispose();
}
