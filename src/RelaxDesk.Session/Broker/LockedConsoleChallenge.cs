using System.Security.Cryptography;
using RelaxDesk.Core;

namespace RelaxDesk.Session;

// The broker creates one challenge inside the authenticated local request
// and consumes it before authorizing a session transition or a worker.
internal sealed class LockedConsoleChallenge(SessionAgentIdentity requester, string deviceKey, string tlsFingerprint,
    TimeProvider clock)
{
    static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);
    readonly byte[] nonce = RandomNumberGenerator.GetBytes(32);
    readonly long issued = clock.GetTimestamp();
    int used;

    public byte[] Nonce => (byte[])nonce.Clone();

    public bool TryVerify(SessionAgentIdentity peer, byte[] signature, Func<string, bool> isTrusted)
    {
        if (Interlocked.Exchange(ref used, 1) != 0 || peer != requester ||
            clock.GetElapsedTime(issued) >= Lifetime || signature.Length != 64)
            return false;

        using var key = DeviceIdentity.Import(deviceKey);
        return DeviceIdentity.VerifyLockedConsole(key, nonce, tlsFingerprint, signature) &&
            isTrusted(DeviceIdentity.Fingerprint(key));
    }
}
