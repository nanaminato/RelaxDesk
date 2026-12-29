using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Core.Transport;

public static class ApprovedCandidateQuery
{
    public const string RequestKind = "approved-candidates-request-v2";
    public const string DeniedKind = "approved-candidates-denied-v2";
    public const string ChallengeKind = "approved-candidates-challenge-v2";
    public const string ProofKind = "approved-candidates-proof-v2";

    public static async Task<IPEndPoint[]> Fetch(DeviceRelayTarget target, ECDsa deviceKey,
        AddressFamilyPreference preference, CancellationToken cancellation,
        Func<DeviceDirectorySettings, ECDsa>? openViewerKey = null, Action? denied = null,
        Action<string>? stage = null)
    {
        if (!DeviceDirectoryProtocol.IsHash(target.HostFingerprint))
            throw new AuthenticationException("A pinned Host is required for candidate discovery");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        using var relay = new DeviceRelayTransport(target) { OpenViewerKey = openViewerKey, OpeningStage = stage };
        var connection = await relay.OpenAsync(target.DeviceId, 0, SessionStreamKind.Control, deadline.Token);
        using var tls = new SslStream(connection.Stream, false, (_, cert, _, _) =>
            cert is not null && target.MatchesFingerprint(cert.GetCertHashString(HashAlgorithmName.SHA256)));
        stage?.Invoke("tls");
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "RelaxDesk", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, deadline.Token);
        stage?.Invoke("authorization");
        return await Exchange(tls, target.HostFingerprint, deviceKey, preference, deadline.Token, denied);
    }

    public static async Task<IPEndPoint[]> Exchange(SslStream pinnedHost, string fingerprint, ECDsa deviceKey,
        AddressFamilyPreference preference, CancellationToken cancellation, Action? denied = null)
    {
        if (!pinnedHost.IsAuthenticated || !DeviceDirectoryProtocol.IsHash(fingerprint) ||
            pinnedHost.RemoteCertificate?.GetCertHashString(HashAlgorithmName.SHA256) != fingerprint)
            throw new AuthenticationException("A pinned Host is required for candidate discovery");
        await Wire.Write(pinnedHost, new(RequestKind, DeviceKey: DeviceIdentity.Export(deviceKey),
            AddressFamilyPreference: preference.WireName()), cancellation);
        var challenge = await Wire.Read(pinnedHost, cancellation, 2048);
        if (challenge == new Packet(FullControlProtocol.UpdateRequired)) return [];
        if (challenge == new Packet(DeniedKind))
        {
            denied?.Invoke();
            return [];
        }
        if (challenge.Data is not { Length: 32 } nonce || challenge != new Packet(ChallengeKind, Data: nonce))
            throw new AuthenticationException("Invalid candidate query challenge");
        var signature = DeviceIdentity.SignCandidateQuery(deviceKey, nonce, fingerprint);
        await Wire.Write(pinnedHost, new(ProofKind, Data: signature), cancellation);
        var candidates = await DirectTcpCandidates.Receive(pinnedHost, cancellation, DeniedKind, denied);
        return candidates.Where(endpoint => preference.Allows(endpoint.Address)).ToArray();
    }
}
