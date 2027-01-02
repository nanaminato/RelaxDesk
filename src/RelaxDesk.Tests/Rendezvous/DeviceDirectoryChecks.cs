using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

internal static class DeviceDirectoryChecks
{
    private const string Route = "/v1/directory";

    public static async Task Run(string? hostPath = null, IceRelayFixture? ice = null, TimeSpan? soakDuration = null, string? signInTest = null)
    {
        CheckRelayCapacity();
        var folder = Directory.CreateTempSubdirectory("relaxdesk-directory-");
        try { await RunChecks(folder.FullName, hostPath, ice, soakDuration, signInTest); }
        finally { folder.Delete(recursive: true); }
    }

    private static void CheckRelayCapacity()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Relay:MaxHosts"] = "3",
            ["Relay:MaxSessions"] = "2",
            ["Relay:MaxSessionsPerHost"] = "1",
            ["Relay:MaxPendingChannels"] = "1"
        }).Build();
        var broker = new RelayBroker(TimeProvider.System, RelayLimits.Read(configuration));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string proof = DeviceIdentity.Export(key);
        RelayBroker.Host? Join(string id) => broker.Join(broker.Authorize(id)!);
        var first = Join("first") ?? throw new IOException("First Relay Host rejected");
        var second = Join("second") ?? throw new IOException("Second Relay Host rejected");
        var third = Join("third") ?? throw new IOException("Third Relay Host rejected");
        var firstSession = broker.StartSession(first.Id, proof) ?? throw new IOException("First Relay session rejected");
        var secondSession = broker.StartSession(second.Id, proof) ?? throw new IOException("Second Relay session rejected");
        if (Join("fourth") is not null ||
            broker.StartSession(first.Id, proof) is not null ||
            broker.StartSession(third.Id, proof) is not null)
            throw new IOException("Relay capacity or per-Host isolation failed");
        const SessionStreamKind control = SessionStreamKind.Control;
        var pending = broker.StartTunnel(firstSession, control, 1, DeviceRelayProtocol.SignViewer(key, firstSession, control, 1), out _)
                      ?? throw new IOException("First waiting channel rejected");
        if (broker.StartTunnel(secondSession, control, 1, null, out bool unauthorized) is not null || unauthorized ||
            broker.StartTunnel(secondSession, control, 1, DeviceRelayProtocol.SignViewer(key, secondSession, control, 1), out bool atCapacity) is not null || !atCapacity)
            throw new IOException("Relay did not distinguish a full queue from invalid proof");
        broker.Leave(first);
        if (broker.ClaimTunnel(pending.Ticket, control) is not null ||
            broker.StartTunnel(secondSession, control, 1, DeviceRelayProtocol.SignViewer(key, secondSession, control, 1), out _) is null)
            throw new IOException("Relay pending channel capacity was not released after Host disconnect");
        if (Join("fourth") is null) throw new IOException("Relay Host capacity was not released");
        if (broker.StartSession(third.Id, proof) is null) throw new IOException("Relay session capacity was not released");
        Console.WriteLine("PASS configurable Relay Host and session capacity with cleanup");
    }

    private static async Task RunChecks(string folder, string? hostPath, IceRelayFixture? ice, TimeSpan? soakDuration, string? signInTest)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(80) + (soakDuration ?? TimeSpan.Zero));
#if WINDOWS
        if (DeviceRelayChecks.NetLabPath is not null && VideoLab.RunSeconds > 16)
            deadline.CancelAfter(TimeSpan.FromSeconds(VideoLab.RunSeconds + 32));
#endif
        var ct = deadline.Token;
        int checks = 0;
        void Check(bool condition, string contract)
        {
            if (!condition) throw new InvalidOperationException(contract);
            checks++;
        }
        string validNamespace = Guid.NewGuid().ToString("D");
        Check(DeviceDirectorySettings.Parse(" https://directory.example:8443 ", validNamespace)?.Origin.Port == 8443 &&
              DeviceDirectorySettings.Parse("http://directory.example", validNamespace) is null &&
              DeviceDirectorySettings.Parse("https://directory.example/path", validNamespace) is null &&
              DeviceDirectorySettings.Parse("https://user@directory.example", validNamespace) is null &&
              DeviceDirectorySettings.Parse("https://directory.example", Guid.Empty.ToString()) is null,
            "Directory settings accept only an HTTPS origin and a valid server namespace");
        var catalogOrigin = new Uri("https://catalog.example/");
        var catalogServer = new DeviceDirectorySettings(catalogOrigin, Guid.NewGuid());
        var pinnedCatalogServer = catalogServer with { CertificateSha256 = new('B', 64), UseSystemProxy = false };
        var otherCatalogServer = new DeviceDirectorySettings(catalogOrigin, Guid.NewGuid());
        var catalog = DeviceDirectoryCatalog.Merge([
            catalogServer, null, pinnedCatalogServer, otherCatalogServer,
            catalogServer with { Origin = new Uri("http://insecure.example/") },
            catalogServer with { CertificateSha256 = new string('x', 64) }
        ]);
        Check(catalog.Length == 2 && catalog[0] == (catalogServer with { CertificateSha256 = new('B', 64) }) &&
              catalog[0].UseSystemProxy && catalog[1] == otherCatalogServer &&
              DeviceDirectoryCatalog.Same(catalog[1], otherCatalogServer),
            "Relay server catalog deduplicates identity, retains pins and rejects invalid entries");

        using var hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var viewerIdentity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECDsa OpenViewer() => ECDsa.Create(viewerIdentity.ExportParameters(true));
        using var certKey = RSA.Create(2048);
        var certRequest = new CertificateRequest("CN=localhost", certKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        certRequest.CertificateExtensions.Add(san.Build());
        using var cert = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        string certPath = Path.Combine(folder, "directory.pfx");
        string certPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        File.WriteAllBytes(certPath, cert.Export(X509ContentType.Pfx, certPassword));
        string database = Path.Combine(folder, "directory.db");
        var time = new ManualTime();

        bool udp = DeviceRelayChecks.RelayQuicConnect is not null;
        int udpPort = 0;
        if (udp)
        {
            using var reserve = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            udpPort = ((IPEndPoint)reserve.Client.LocalEndPoint!).Port;
        }
        await using var nat = DeviceRelayChecks.NatMode is { } mode ? new RelayNat(udpPort, mode) : null;
        WebApplication CreateServer(bool verifyQuota = false, bool soak = false, bool relayFixture = false) => DirectoryServer.Create(
        ["--Access:Mode", "Public", "--urls", "https://127.0.0.1:0;http://127.0.0.1:0", "--Directory:Database", database,
            "--Kestrel:Certificates:Default:Path", certPath, "--Kestrel:Certificates:Default:Password", certPassword,
            "--Logging:LogLevel:Default", "Warning", "--Relay:ChannelByteLimit",
            verifyQuota ? "131072" : "17179869184",
            "--Relay:Udp:Enabled", (udp && relayFixture).ToString(), "--Relay:Udp:Listen", "127.0.0.1",
            "--Relay:Udp:Port", udpPort.ToString(), "--Relay:Udp:AdvertisedPort", (nat?.Port ?? udpPort).ToString(),
            "--Relay:PairTimeoutSeconds", verifyQuota ? "1" : "12",
            "--Relay:IdleSeconds", verifyQuota || ice?.DirectTcpSoak == true || ice?.ControlIdleSoak == true || ice?.BackgroundIdleSoak == true ? "30" : "3600",
            "--Relay:MaxSessions", verifyQuota || soak ? "3" : "128",
            "--Relay:MaxPendingChannels", verifyQuota ? "1" : "256"], udp && relayFixture ? TimeProvider.System : time);

        SocketsHttpHandler HandlerFor(X509Certificate2 trusted) => new()
        {
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { trusted } }
            }
        };
        SocketsHttpHandler TrustedHandler() => HandlerFor(cert);
#if WINDOWS
        if (DeviceRelayChecks.NetLabPath is null && DeviceRelayChecks.LabSide is null)
#endif
            if (signInTest is null && ice?.PathScenario is null) await AdminChecks.Run(folder, certPath, certPassword, TrustedHandler, ct);

        string hostPublicKey = DeviceIdentity.Export(hostKey);
        string fingerprint = new('A', 64);
        string updatedFingerprint = new('B', 64);
        Guid serverId;
        string hostId, otherId;
        string previousRelayGrant;
        await using (var server = CreateServer(relayFixture: DeviceRelayChecks.LabSide is not null))
        {
            await server.StartAsync(ct);
            var https = new Uri(server.Urls.Single(url => url.StartsWith("https://", StringComparison.Ordinal)));
            using var wire = new HttpClient(TrustedHandler()) { BaseAddress = https };
            serverId = (await wire.GetFromJsonAsync<DeviceDirectoryServer>(Route, ct))!.ServerId;
            Check(serverId != Guid.Empty, "Persistent server namespace");
            if (ice?.PathScenario is not null)
            {
                try
                {
                    await DeviceRelayChecks.Run(new(https, serverId, cert.GetCertHashString(HashAlgorithmName.SHA256)),
                        TrustedHandler, hostPath, folder, ct, ice);
                }
                finally { await server.StopAsync(ct); }
                return;
            }
            if (signInTest is not null)
            {
                try
                {
                    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
                    foreach (string arg in new[] { Path.GetFullPath(signInTest), "--signin-relay", https.AbsoluteUri,
                        serverId.ToString(), cert.GetCertHashString(HashAlgorithmName.SHA256) }) start.ArgumentList.Add(arg);
                    using var probe = Process.Start(start) ?? throw new IOException("Could not start sign-in probe");
                    await probe.WaitForExitAsync(ct);
                    Check(probe.ExitCode == 0, "Sign-in over HTTPS/WSS relay");
                }
                finally { await server.StopAsync(ct); }
                return;
            }
#if WINDOWS
            if (DeviceRelayChecks.LabSide is not null)
            {
                try
                {
                    await DeviceRelayChecks.RunRelayLab(hostPath!, folder, new(https, serverId, cert.GetCertHashString(HashAlgorithmName.SHA256)),
                        TrustedHandler, wire, ct);
                }
                finally { await server.StopAsync(ct); }
                return;
            }
            if (DeviceRelayChecks.NetLabPath is not null)
            {
                try
                {
                    await DeviceRelayChecks.RunNetLab(hostPath!, folder, new(https, serverId, cert.GetCertHashString(HashAlgorithmName.SHA256)),
                        TrustedHandler, wire, ct);
                }
                finally { await server.StopAsync(ct); }
                return;
            }
#endif
            using var directory = new DeviceDirectoryClient(https, serverId, TrustedHandler());
            Check(await directory.SupportsSignInRelay(ct), "Relay advertises delegated login capability");
            using var wrongNamespace = new DeviceDirectoryClient(https, Guid.NewGuid(), TrustedHandler());

            using (var denied = await wire.GetAsync(new Uri(server.Urls.Single(url => url.StartsWith("http://", StringComparison.Ordinal)) + Route), ct))
                Check(denied.StatusCode == HttpStatusCode.Forbidden, "Plain HTTP is refused");
            using (var untrusted = new DeviceDirectoryClient(https, serverId))
            {
                try { await untrusted.Lookup("100000000", ct); throw new InvalidOperationException("Untrusted TLS accepted"); }
                catch (HttpRequestException error) when (DeviceDirectoryClient.IsAuthenticationFailure(error)) { checks++; }
            }
            try { await wrongNamespace.Register(hostKey, fingerprint, ct); throw new InvalidOperationException("Wrong namespace accepted"); }
            catch (AuthenticationException) { checks++; }

            var settings = new DeviceDirectorySettings(https, serverId);
            var offered = await DeviceDirectoryClient.VerifyEndpoint(settings, ct);
            Check(offered?.Sha256 == cert.GetCertHashString(HashAlgorithmName.SHA256), "Untrusted directory certificate offered for confirmation");
            var pinned = settings with { CertificateSha256 = offered!.Sha256 };
            var rejected = await DeviceDirectoryClient.Discover(https, false, (_, _, _) => Task.FromResult(false), ct);
            Check(rejected is null, "Address-only discovery stops on certificate rejection");
            var discovered = await DeviceDirectoryClient.Discover(https, false,
                (origin, candidate, _) => Task.FromResult(origin == https && candidate.Sha256 == offered.Sha256), ct);
            Check(discovered == (pinned with { UseSystemProxy = false }), "Address-only HTTPS discovery retains ID, certificate and proxy");
            Check(await DeviceDirectoryClient.VerifyEndpoint(pinned, ct) is null, "Confirmed certificate and directory UUID accepted");
            try
            {
                await DeviceDirectoryClient.VerifyEndpoint(pinned with { ServerId = Guid.NewGuid() }, ct);
                throw new InvalidOperationException("Pinned endpoint accepted the wrong namespace");
            }
            catch (AuthenticationException) { checks++; }
            using (var stalePin = new DeviceDirectoryClient(pinned with { CertificateSha256 = new string('F', 64) }))
            {
                try { await stalePin.Lookup("100000000", ct); throw new InvalidOperationException("Changed pinned certificate accepted"); }
                catch (HttpRequestException error) when (DeviceDirectoryClient.IsAuthenticationFailure(error)) { checks++; }
            }

            var register = new DeviceDirectoryChallengeRequest(DeviceDirectoryOperation.Register, hostPublicKey, fingerprint);
            async Task<DeviceDirectoryChallenge> Challenge(DeviceDirectoryChallengeRequest request)
            {
                using var response = await wire.PostAsJsonAsync(Route + "/challenge", request, ct);
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<DeviceDirectoryChallenge>(ct))!;
            }
            async Task<HttpStatusCode> Prove(DeviceDirectoryChallenge challenge, ECDsa signer, DeviceDirectoryChallengeRequest transcript)
            {
                using var response = await wire.PostAsJsonAsync(Route + "/proof",
                    new DeviceDirectoryProof(challenge.Nonce, DeviceDirectoryProtocol.Sign(signer, challenge, transcript)), ct);
                return response.StatusCode;
            }

            var forged = await Challenge(register);
            Check(await Prove(forged, otherKey, register) == HttpStatusCode.Unauthorized, "Different private key cannot register Host");
            Check(await Prove(forged, hostKey, register) == HttpStatusCode.Unauthorized, "Rejected proof consumes the challenge");
            var swappedPin = await Challenge(register);
            Check(await Prove(swappedPin, hostKey, register with { HostFingerprint = updatedFingerprint }) == HttpStatusCode.Unauthorized,
                "Certificate fingerprint is bound to proof");
            var swappedNamespace = await Challenge(register);
            Check(await Prove(swappedNamespace with { ServerId = Guid.NewGuid() }, hostKey, register) == HttpStatusCode.Unauthorized,
                "Server namespace is bound to proof");
            var expired = await Challenge(register);
            time.Advance(DeviceDirectory.ChallengeLifetime);
            Check(await Prove(expired, hostKey, register) == HttpStatusCode.Unauthorized, "Challenge expires at boundary");

            var fresh = await Challenge(register);
            Check(await Prove(fresh, hostKey, register) == HttpStatusCode.OK, "Owner can register");
            Check(await Prove(fresh, hostKey, register) == HttpStatusCode.Unauthorized, "Successful proof cannot be replayed");
            hostId = (await directory.Register(hostKey, fingerprint, ct))!.DeviceId;
            using var agentKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var delegation = DirectoryDelegation.Issue(serverId, hostKey, agentKey, fingerprint);
            using var bootDirectory = new DeviceDirectoryClient(https, serverId, TrustedHandler()) { SignInDelegation = delegation };
            Check((await bootDirectory.Heartbeat(agentKey, ct))?.DeviceId == hostId &&
                (await bootDirectory.AuthorizeRelayHost(agentKey, ct))?.RelayToken is not null, "Boot agent uses original device ID");
            using var forgedDirectory = new DeviceDirectoryClient(https, serverId, TrustedHandler())
                { SignInDelegation = delegation with { Pin = new string('0', 64) } };
            Check(await forgedDirectory.Heartbeat(agentKey, ct) is null, "Invalid relay delegation rejected");
            using (var capabilities = await wire.GetFromJsonAsync<JsonDocument>("/v1/guest-p2p", ct))
                Check(!capabilities!.RootElement.GetProperty("enabled").GetBoolean(), "Guest mode is opt-in");
            var policy = server.Services.GetRequiredService<AccessPolicies>();
            Check(policy.Set(AccessMode.P2POnly, AccessMode.Public), "direct-only mode");
            using (var blocked = await wire.PostAsJsonAsync(DeviceRelayProtocol.SessionPath,
                new DeviceRelayRequest(serverId, hostId, hostPublicKey), ct))
                Check(blocked.StatusCode == HttpStatusCode.Forbidden, "Signaling-only deployment denies business Relay");
            using (var guestSockets = new HttpMessageInvoker(TrustedHandler()))
                await GuestSignalChecks.Run(new(new(https, serverId), hostId, fingerprint), hostKey, guestSockets, ct);
            Check(policy.Set(AccessMode.Mixed, AccessMode.P2POnly), "mixed mode");
            var invites = new ViewerAccessStore(database, time);
            var past = new ViewerAccessStore(database, new PastClock());
            string expiredInvite = past.Issue();
            using var expiredClient = new DeviceDirectoryClient(https, serverId, TrustedHandler()) { OpenViewerKey = OpenViewer };
            try { await expiredClient.Redeem(expiredInvite, ct); throw new InvalidOperationException("Expired code accepted"); }
            catch (AuthenticationException) { Check(true, "Expired Viewer invitation rejected"); }
            string invitation = invites.Issue();
            using var viewerDirectory = new DeviceDirectoryClient(https, serverId, TrustedHandler()) { OpenViewerKey = OpenViewer };
            using var unapproved = new DeviceDirectoryClient(https, serverId, TrustedHandler())
                { OpenViewerKey = () => ECDsa.Create(ECCurve.NamedCurves.nistP256) };
            var reservation = new DeviceRelayRequest(serverId, hostId, DeviceIdentity.Export(otherKey));
            async Task<HttpStatusCode> Reserve(Func<ECDsa>? signer)
            {
                using var result = await ViewerAccess.Post(wire, https, serverId, DeviceRelayProtocol.SessionPath,
                    reservation, hostId, reservation.ViewerKey, signer, ct);
                return result.StatusCode;
            }
            Check(await Reserve(null) == HttpStatusCode.Unauthorized &&
                await Reserve(OpenViewer) == HttpStatusCode.Unauthorized, "Guest mode never grants a relay session");
            await viewerDirectory.Redeem(invitation, ct);
            try { await unapproved.Redeem(invitation, ct); throw new InvalidOperationException("Invite replay accepted"); }
            catch (AuthenticationException) { Check(true, "Invite single use"); }
            var joined = (await directory.AuthorizeRelayHost(hostKey, ct))!;
            using (var guestSockets = new HttpMessageInvoker(TrustedHandler()))
            using (var online = await DeviceRelayProtocol.Open(https, DeviceRelayProtocol.HostSignalPath,
                       joined.RelayToken!, ct, invoker: guestSockets))
            {
                Check(await Reserve(OpenViewer) == HttpStatusCode.OK, "Invited Viewer may reserve an online Host");
                Check(await Reserve(unapproved.OpenViewerKey) == HttpStatusCode.Unauthorized, "Other Viewer cannot reserve");
            }
            Check(policy.Set(AccessMode.Private, AccessMode.Mixed), "private mode");
            Check((await viewerDirectory.Lookup(hostId, ct))?.DeviceId == hostId, "Signed directory lookup");
            try { await unapproved.Lookup(hostId, ct); throw new InvalidOperationException("Unapproved lookup accepted"); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
            { Check(true, "Restricted lookup rejects unapproved Viewer"); }
            Check(policy.Set(AccessMode.Public, AccessMode.Private), "public mode");
            // Leave the invitation challenge burst in its own per-source rate window.
            await Task.Delay(TimeSpan.FromMilliseconds(1100), ct);
            otherId = (await directory.Register(otherKey, fingerprint, ct))!.DeviceId;
            using (var pinnedDirectory = new DeviceDirectoryClient(pinned))
            using (var pinnedSockets = new HttpMessageInvoker(DeviceDirectoryTls.Handler(pinned)))
            {
                var authorization = await pinnedDirectory.AuthorizeRelayHost(hostKey, ct);
                using var signal = await DeviceRelayProtocol.Open(https, DeviceRelayProtocol.HostSignalPath,
                    authorization!.RelayToken!, ct, invoker: pinnedSockets);
                Check(signal.State == WebSocketState.Open, "Confirmed certificate works for HTTPS and WSS Relay");
            }
            await CheckProxySelection(pinned, hostKey, ct);
            checks++;
            Check(DeviceDirectoryProtocol.IsDeviceId(hostId) && otherId != hostId, "Distinct nine-digit IDs");
            Check(await directory.Lookup(hostId, ct) == new DeviceDirectoryEntry(hostId, hostPublicKey, fingerprint), "Lookup returns signed binding");
            using (var reply = await wire.PostAsJsonAsync(Route + "/lookup", new DeviceDirectoryLookup(hostId), ct))
            {
                reply.EnsureSuccessStatusCode();
                using var payload = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
                var result = payload.RootElement;
                Check(result.EnumerateObject().Select(field => field.Name).ToHashSet().SetEquals(["serverId", "entry"]) &&
                      result.GetProperty("entry").EnumerateObject().Select(field => field.Name).ToHashSet()
                          .SetEquals(["deviceId", "publicKey", "hostFingerprint"]),
                    "Public lookup must expose only directory identity and certificate binding");
            }
            try { await wrongNamespace.Lookup(hostId, ct); throw new InvalidOperationException("Wrong lookup namespace accepted"); }
            catch (AuthenticationException) { checks++; }

            using (var overwrite = await wire.PostAsJsonAsync(Route + "/challenge",
                       new { register.Operation, PublicKey = DeviceIdentity.Export(otherKey), register.HostFingerprint, DeviceId = hostId }, ct))
                Check(overwrite.StatusCode == HttpStatusCode.BadRequest, "Registration cannot nominate an existing device ID");

            var heartbeat = new DeviceDirectoryChallengeRequest(DeviceDirectoryOperation.Heartbeat, hostPublicKey);
            var wrongOperation = await Challenge(heartbeat);
            Check(await Prove(wrongOperation, hostKey, heartbeat with { Operation = DeviceDirectoryOperation.Revoke }) == HttpStatusCode.Unauthorized,
                "Proof cannot change operation");
            time.Advance(TimeSpan.FromSeconds(60));
            Check((await directory.Heartbeat(hostKey, ct))?.DeviceId == hostId, "Owner heartbeat renews lease");
            time.Advance(TimeSpan.FromSeconds(35));
            Check(await directory.Lookup(hostId, ct) is not null && await directory.Lookup(otherId, ct) is null,
                "Heartbeats extend only the owner's lease");
            Check(await directory.Heartbeat(otherKey, ct) is null, "Expired lease requires registration");
            Check((await directory.Register(otherKey, fingerprint, ct))?.DeviceId == otherId, "Lease expiry preserves registration");

            var revoke = new DeviceDirectoryChallengeRequest(DeviceDirectoryOperation.Revoke, hostPublicKey);
            var forgedRevoke = await Challenge(revoke);
            Check(await Prove(forgedRevoke, otherKey, revoke) == HttpStatusCode.Unauthorized, "Different key cannot revoke device");
            var rotationBroker = server.Services.GetRequiredService<RelayBroker>();
            using var oldPublisher = new DeviceDirectoryClient(https, serverId, TrustedHandler()) { PublishedFingerprint = fingerprint };
            var oldBridge = rotationBroker.Join((await oldPublisher.AuthorizeRelayHost(hostKey, ct))!.RelayToken!)!;
            var unusedGrant = (await oldPublisher.AuthorizeRelayHost(hostKey, ct))!.RelayToken!;
            var viewerProof = DeviceIdentity.Export(viewerIdentity);
            var oldSession = rotationBroker.StartSession(hostId, viewerProof)!;
            var oldTunnel = rotationBroker.StartTunnel(oldSession, SessionStreamKind.Control, 1,
                DeviceRelayProtocol.SignViewer(viewerIdentity, oldSession, SessionStreamKind.Control, 1), out _)!;
            Check(oldBridge.Offers.Reader.TryRead(out _), "Original bridge received the control offer");
            Check((await directory.Register(hostKey, fingerprint, ct))?.HostFingerprint == fingerprint &&
                !oldTunnel.Group.Lifetime.IsCancellationRequested, "Same certificate registration preserves the Relay");
            var unboundRelay = new DeviceDirectoryChallengeRequest(DeviceDirectoryOperation.RelayHost, hostPublicKey);
            Check(await Prove(await Challenge(unboundRelay), hostKey, unboundRelay) == HttpStatusCode.Conflict,
                "A legacy bridge cannot displace a certificate-bound Relay");
            Check((await directory.Register(hostKey, updatedFingerprint, ct))?.DeviceId == hostId &&
                  (await directory.Lookup(hostId, ct))?.HostFingerprint == updatedFingerprint, "Owner can rotate TLS pin without changing ID");
            Check(oldTunnel.Group.Lifetime.IsCancellationRequested && oldBridge.Offers.Reader.Completion.IsCompleted &&
                rotationBroker.Join(unusedGrant) is null && rotationBroker.StartSession(hostId, viewerProof) is null,
                "Changing the directory certificate retires old Relay sessions and unspent grants");
            foreach (var operation in new[] { DeviceDirectoryOperation.Heartbeat, DeviceDirectoryOperation.RelayHost })
            {
                var staleRequest = new DeviceDirectoryChallengeRequest(operation, hostPublicKey, fingerprint);
                Check(await Prove(await Challenge(staleRequest), hostKey, staleRequest) == HttpStatusCode.Conflict,
                    "A previous certificate cannot renew or reclaim the new registration");
            }
            Check(await bootDirectory.AuthorizeRelayHost(agentKey, ct) is null &&
                (await directory.Lookup(hostId, ct))?.HostFingerprint == updatedFingerprint,
                "Stale sign-in delegation cannot reclaim the Relay after certificate rotation");
            var pendingBeforeRevoke = await Challenge(register);
            Check((await directory.Revoke(hostKey, ct))?.DeviceId == hostId &&
                  await directory.Lookup(hostId, ct) is null, "Revocation removes online entry");
            Check(await Prove(pendingBeforeRevoke, hostKey, register) == HttpStatusCode.Unauthorized &&
                  await directory.Heartbeat(hostKey, ct) is null, "Revocation invalidates pending registration and future heartbeats");
            previousRelayGrant = (await directory.AuthorizeRelayHost(otherKey, ct))?.RelayToken
                                 ?? throw new IOException("Expected an unused Relay grant before restart");
            await server.StopAsync(ct);
        }

        await using (var restarted = CreateServer())
        {
            await restarted.StartAsync(ct);
            var https = new Uri(restarted.Urls.Single(url => url.StartsWith("https://", StringComparison.Ordinal)));
            using var directory = new DeviceDirectoryClient(https, serverId, TrustedHandler());
            using var sockets = new HttpMessageInvoker(TrustedHandler());
            Check(await directory.Lookup(otherId, ct) is null, "Restart clears in-memory leases");
            Check((await directory.Register(otherKey, fingerprint, ct))?.DeviceId == otherId, "Restart preserves namespace and ID");
            var restored = restarted.Services.GetRequiredService<AccessPolicies>();
            Check(restored.Set(AccessMode.Private, AccessMode.Public), "restore public mode then restrict");
            using (var approved = new DeviceDirectoryClient(https, serverId, TrustedHandler()) { OpenViewerKey = OpenViewer })
            {
                Check((await approved.Lookup(otherId, ct))?.DeviceId == otherId, "Viewer enrollment survives restart");
                var access = restarted.Services.GetRequiredService<ViewerAccessStore>();
                var broker = restarted.Services.GetRequiredService<RelayBroker>();
                var active = access.Active().Single();
                var registered = broker.Join(broker.Authorize(otherId)!)!;
                var session = broker.StartSession(otherId, DeviceIdentity.Export(viewerIdentity), active.Id)!;
                var pending = broker.StartTunnel(session, SessionStreamKind.Control, 1,
                    DeviceRelayProtocol.SignViewer(viewerIdentity, session, SessionStreamKind.Control, 1), out _)!;
                Check(access.Revoke(active.Id) && !access.Revoke(active.Id), "CLI revocation is single use");
                try { await Task.Delay(TimeSpan.FromSeconds(6), pending.Group.Lifetime.Token); }
                catch (OperationCanceledException) when (pending.Group.Lifetime.IsCancellationRequested) { }
                Check(pending.Group.Lifetime.IsCancellationRequested, "Revocation monitor closes reserved channels");
                broker.Leave(registered);
                try { await approved.Lookup(otherId, ct); throw new InvalidOperationException("Revoked key accepted"); }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
                { Check(true, "Revoked Viewer cannot query"); }
                string freshCode = access.Issue();
                try { await approved.Redeem(freshCode, ct); throw new InvalidOperationException("Revoked key reactivated"); }
                catch (AuthenticationException) { Check(true, "Invite cannot restore revoked identity"); }
                using var replacementViewer = new DeviceDirectoryClient(https, serverId, TrustedHandler())
                    { OpenViewerKey = () => ECDsa.Create(otherKey.ExportParameters(true)) };
                await replacementViewer.Redeem(freshCode, ct);
                Check(access.Active().Single().Id != active.Id, "Failed redemption leaves invite usable");
            }
            Check(restored.Set(AccessMode.Public, AccessMode.Private), "restore public access");
            Check(await directory.Register(hostKey, fingerprint, ct) is null, "Restart preserves revocation");
            try
            {
                using var stale = await DeviceRelayProtocol.Open(https, DeviceRelayProtocol.HostSignalPath,
                    previousRelayGrant, ct, invoker: sockets);
                throw new InvalidOperationException("Restart accepted an unused Relay grant issued before shutdown");
            }
            catch (WebSocketException) { checks++; }
            string freshGrant = (await directory.AuthorizeRelayHost(otherKey, ct))?.RelayToken
                                ?? throw new IOException("Registered Host could not obtain a fresh Relay grant after restart");
            using (var signal = await DeviceRelayProtocol.Open(https, DeviceRelayProtocol.HostSignalPath,
                       freshGrant, ct, invoker: sockets))
                Check(signal.State == WebSocketState.Open, "Host reconnects to Relay after restart with a fresh grant");
            using var presenceStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            List<DeviceDirectoryPresenceState> presence = [];
            int delayCount = 0;
            await DeviceDirectoryPresence.Run(directory,
                () => ECDsa.Create(otherKey.ExportParameters(includePrivateParameters: true)), updatedFingerprint,
                presence.Add, async (interval, token) =>
                {
                    Check(interval == TimeSpan.FromSeconds(delayCount < 3 ? 30 : 15), "Presence retry interval");
                    switch (++delayCount)
                    {
                        case 1: time.Advance(interval); break;
                        case 2:
                            Check((await directory.Lookup(otherId, token))?.HostFingerprint == updatedFingerprint,
                                "A heartbeat preserves the active registration");
                            time.Advance(DeviceDirectory.LeaseLifetime);
                            break;
                        case 3:
                            using (var replacement = new DeviceDirectoryClient(https, serverId, TrustedHandler()))
                                await replacement.Register(otherKey, fingerprint, token);
                            break;
                        case 4: break;
                        default:
                            Check((await directory.Lookup(otherId, token))?.HostFingerprint == fingerprint,
                                "Repeated stale heartbeats cannot overwrite the replacement certificate");
                            presenceStop.Cancel();
                            break;
                    }
                }, presenceStop.Token);
            Check(presence.SequenceEqual(Enumerable.Repeat(new DeviceDirectoryPresenceState(otherId, true), 3)
                .Concat(Enumerable.Repeat(new DeviceDirectoryPresenceState(otherId, false), 2))),
                "Host automatically registers, heartbeats and re-registers after expiry using a stable ID");
            time.Advance(DeviceDirectory.LeaseLifetime);
            Check(await directory.Lookup(otherId, ct) is null, "Stopping publication allows the lease to expire");
            await restarted.StopAsync(ct);
        }

        var ids = new Queue<int>([200_000_000, 200_000_000, 200_000_001]);
        using var collision = new DeviceRegistry(Path.Combine(folder, "collision.db"), ids.Dequeue);
        var first = collision.Register(hostPublicKey, fingerprint);
        var second = collision.Register(DeviceIdentity.Export(otherKey), fingerprint);
        Check(first?.DeviceId == "200000000" && second?.DeviceId == "200000001" && ids.Count == 0,
            "A random ID collision retries without overwriting the existing owner");
        Console.WriteLine($"PASS {checks} device directory contracts over HTTPS and SQLite");

        var outcomes = new ConcurrentDictionary<string, long>();
        long activeTunnels = 0;
        long forwardedBytes = 0;
        var bytesByPath = new ConcurrentDictionary<(string Channel, string Direction), long>();
        var activeSamples = new ConcurrentQueue<long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Name is "relaxdesk.relay.channel_events" or "relaxdesk.relay.active_tunnels" or "relaxdesk.relay.forwarded_bytes")
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
        {
            switch (instrument.Name)
            {
                case "relaxdesk.relay.active_tunnels":
                    activeSamples.Enqueue(Interlocked.Add(ref activeTunnels, count));
                    break;
                case "relaxdesk.relay.forwarded_bytes":
                {
                    Interlocked.Add(ref forwardedBytes, count);
                    if (tags.Length == 2 && tags[0] is { Key: "channel", Value: string channel } &&
                        tags[1] is { Key: "direction", Value: string direction })
                        bytesByPath.AddOrUpdate((channel, direction), count, (_, before) => before + count);
                    break;
                }
                default:
                {
                    if (tags.Length == 1 && tags[0] is { Key: "outcome", Value: string outcome })
                        outcomes.AddOrUpdate(outcome, count, (_, before) => before + count);
                    break;
                }
            }
        });
        listener.Start();
        bool verifyQuota = hostPath is null && soakDuration is null;
        await using (var relayServer = CreateServer(verifyQuota, soak: soakDuration.HasValue, relayFixture: true))
        {
            if (udp)
                relayServer.Use(async (context, next) =>
                {
                    if (context.Request.Path == DeviceRelayProtocol.ViewerPath &&
                        context.Request.Headers[DeviceRelayProtocol.ChannelHeader] == "Control")
                        context.Response.OnStarting(() =>
                        {
                            var grant = context.Response.Headers[DeviceRelayProtocol.MediaGrantHeader].ToString();
                            var broker = relayServer.Services.GetRequiredService<RelayBroker>();
                            DeviceRelayChecks.CutRelayMapping = sequence =>
                            {
                                if (broker.MediaCounts.Endpoints != 2 || broker.RevokeMedia(grant, sequence) != 204 ||
                                    broker.MediaCounts.Endpoints != 0) throw new IOException("Failed to cut UDP mapping");
                            };
                            return Task.CompletedTask;
                        });
                    await next();
                });
            if (hostPath is not null && ice is null && !udp)
                relayServer.Use(async (context, next) =>
                {
                    if (context.Request.Headers[DeviceRelayProtocol.ChannelHeader] == "Control")
                        context.Response.Headers[DeviceRelayProtocol.MediaGrantHeader] =
                            Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    await next();
                });
            await relayServer.StartAsync(ct);
            var relayOrigin = new Uri(relayServer.Urls.Single(url => url.StartsWith("https://", StringComparison.Ordinal)));
            var elapsed = Stopwatch.StartNew();
            DeviceRelayChecks.Nat = nat;
            await DeviceRelayChecks.Run(new(relayOrigin, serverId, cert.GetCertHashString(HashAlgorithmName.SHA256)),
                TrustedHandler, hostPath, folder, ct, ice, verifyQuota, soakDuration, relayOnly: udp);
            DeviceRelayChecks.Nat = null;
            DeviceRelayChecks.CutRelayMapping = null;
            if (nat is not null)
            {
                var broker = relayServer.Services.GetRequiredService<RelayBroker>();
                using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
                drain.CancelAfter(TimeSpan.FromSeconds(3));
                while (broker.MediaCounts != (0, 0, 0, 0)) await Task.Delay(10, drain.Token);
                Console.WriteLine("PASS NAT teardown grants=0 tickets=0 endpoints=0 accounts=0");
            }
            await relayServer.StopAsync(ct);
            if (soakDuration.HasValue)
                Console.WriteLine($"Relay forwarded {forwardedBytes:N0} bytes in {elapsed.Elapsed.TotalSeconds:F1}s ({forwardedBytes / elapsed.Elapsed.TotalSeconds / 1024:F1} KiB/s)");
        }
        if (outcomes.GetValueOrDefault("paired") < 2 || outcomes.GetValueOrDefault("unauthorized") < 1 ||
            verifyQuota && (outcomes.GetValueOrDefault("quota") != 1 || outcomes.GetValueOrDefault("pair_timeout") != 1 ||
                            outcomes.GetValueOrDefault("idle_timeout") != 1))
            throw new IOException("Relay did not publish expected bounded channel outcomes");
        if (Interlocked.Read(ref activeTunnels) != 0 || !activeSamples.Any(count => count >= (hostPath is null ? 3 : 2)))
            throw new IOException("Relay active tunnel metric missed concurrent tunnels or did not drain after shutdown");
        if (bytesByPath.Values.Sum() != forwardedBytes ||
            bytesByPath.GetValueOrDefault(("Control", "viewer_to_host")) <= 0 ||
            bytesByPath.GetValueOrDefault(("Control", "host_to_viewer")) <= 0 ||
            verifyQuota && bytesByPath.GetValueOrDefault(("File", "viewer_to_host")) <= 0)
            throw new IOException("Relay forwarded bytes were not measured by channel and direction");
        if (soakDuration.HasValue)
        {
            Console.WriteLine("PASS Relay soak drained active tunnels at shutdown");
            return;
        }
        Console.WriteLine(hostPath is null
            ? "PASS Relay channel outcome metrics for pairing, rejection, quota, pairing timeout and idle timeout"
            : "PASS Relay channel outcome metrics for pairing and rejection");

        using var replacementKey = RSA.Create(2048);
        var replacementRequest = new CertificateRequest("CN=localhost", replacementKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        replacementRequest.CertificateExtensions.Add(san.Build());
        using var replacement = replacementRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        File.WriteAllBytes(certPath, replacement.Export(X509ContentType.Pfx, certPassword));
        await using var rotated = CreateServer();
        await rotated.StartAsync(ct);
        var rotatedOrigin = new Uri(rotated.Urls.Single(url => url.StartsWith("https://", StringComparison.Ordinal)));
        using var oldTrust = new DeviceDirectoryClient(rotatedOrigin, serverId, TrustedHandler());
        try { await oldTrust.Lookup(otherId, ct); throw new IOException("Old trust accepted a different Relay certificate"); }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError) { }
        using var newTrust = new DeviceDirectoryClient(rotatedOrigin, serverId, HandlerFor(replacement));
        if ((await newTrust.Register(otherKey, fingerprint, ct))?.DeviceId != otherId)
            throw new IOException("Changing Relay TLS certificate unexpectedly changed its namespace or device ID");
        Console.WriteLine("PASS Relay certificate replacement after restart with retained SQLite device identity");
        await rotated.StopAsync(ct);
    }

    private static async Task CheckProxySelection(DeviceDirectorySettings settings, ECDsa hostKey, CancellationToken ct)
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var originalProxy = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://{proxy.LocalEndpoint}");
        try
        {
            var direct = settings with { UseSystemProxy = false };
            using var directDirectory = new DeviceDirectoryClient(direct);
            var directAuthorization = await directDirectory.AuthorizeRelayHost(hostKey, ct);
            using (var directSockets = new HttpMessageInvoker(DeviceDirectoryTls.Handler(direct)))
            using (var directSignal = await DeviceRelayProtocol.Open(settings.Origin, DeviceRelayProtocol.HostSignalPath,
                       directAuthorization!.RelayToken!, ct, invoker: directSockets))
                if (directSignal.State != WebSocketState.Open || proxy.Pending())
                    throw new IOException("Direct HTTPS and WSS must bypass the default proxy");

            using var proxiedDirectory = new DeviceDirectoryClient(settings);
            Task lookup = proxiedDirectory.Lookup("100000000", ct);
            await RejectConnect();
            try { await lookup; throw new IOException("HTTPS did not honor the proxy refusal"); }
            catch (HttpRequestException) { }

            using var proxiedSockets = new HttpMessageInvoker(DeviceDirectoryTls.Handler(settings));
            Task<ClientWebSocket> signal = DeviceRelayProtocol.Open(settings.Origin, DeviceRelayProtocol.HostSignalPath,
                directAuthorization.RelayToken!, ct, invoker: proxiedSockets);
            await RejectConnect();
            try { using var unexpected = await signal; throw new IOException("WSS did not honor the proxy refusal"); }
            catch (WebSocketException) { }
        }
        finally { HttpClient.DefaultProxy = originalProxy; }

        async Task RejectConnect()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = await proxy.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            var request = await reader.ReadLineAsync(deadline.Token);
            if (request != $"CONNECT {settings.Origin.Authority} HTTP/1.1")
                throw new IOException("Relay traffic did not tunnel through the default HTTP proxy");
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), deadline.Token);
        }
    }

    private sealed class PastClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddHours(-1);
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _now, duration.Ticks);
    }
}
