using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Session.Deployment;

namespace RelaxDesk.Session.Broker;

internal static class LockedConsoleAuthorization
{
    private const long LifetimeMs = 15_000;
    private const string Kind = "locked-console-profile-v2";

    internal static Packet Create(string deviceKey, string tlsFingerprint, Guid policyRevision, long now) =>
        new(Kind, Sequence: now + LifetimeMs, Text: tlsFingerprint, Origin: policyRevision.ToString("N"),
            DeviceKey: deviceKey);

    internal static bool IsValid(Packet profile, long now) =>
        profile.Sequence > now && profile.Sequence - now <= LifetimeMs &&
        profile.DeviceKey is { Length: > 0 and <= 160 } &&
        ServiceFilePolicy.ValidFingerprint(profile.Text) &&
        Guid.TryParseExact(profile.Origin, "N", out _) &&
        profile == new Packet(Kind, Sequence: profile.Sequence, Text: profile.Text, Origin: profile.Origin,
            DeviceKey: profile.DeviceKey);
}

// The broker creates one challenge inside the authenticated local request
// and consumes it before authorizing a session transition or a worker.
internal sealed class LockedConsoleChallenge(SessionAgentIdentity requester, string deviceKey, string tlsFingerprint,
    TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);
    private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(32);
    private readonly long _issued = clock.GetTimestamp();
    private int _used;

    public byte[] Nonce => (byte[])_nonce.Clone();

    public bool TryVerify(SessionAgentIdentity peer, byte[] signature, Func<string, bool> isTrusted)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0 || peer != requester ||
            clock.GetElapsedTime(_issued) >= Lifetime || signature.Length != 64)
            return false;

        using var key = DeviceIdentity.Import(deviceKey);
        return DeviceIdentity.VerifyLockedConsole(key, _nonce, tlsFingerprint, signature) &&
            isTrusted(DeviceIdentity.Fingerprint(key));
    }
}
