using System.Security.Cryptography;
using System.Text;

namespace RelaxDesk.Core.Rendezvous;

public enum DeviceDirectoryOperation { Register, Heartbeat, Revoke, RelayHost }

public sealed record DeviceDirectoryChallengeRequest(DeviceDirectoryOperation Operation, string PublicKey, string? HostFingerprint = null);
public sealed record DeviceDirectoryChallenge(Guid ServerId, string Nonce);
public sealed record DeviceDirectoryProof(string Nonce, byte[] Signature);
public sealed record DeviceDirectoryRegistration(string DeviceId, string? RelayToken = null);
public sealed record DeviceDirectoryLookup(string DeviceId);
public sealed record DeviceDirectoryEntry(string DeviceId, string PublicKey, string HostFingerprint);
public sealed record DeviceDirectoryLookupResult(Guid ServerId, DeviceDirectoryEntry? Entry);
public sealed record DeviceDirectoryServer(Guid ServerId);

public static class DeviceDirectoryProtocol
{
    public static bool IsDeviceId(string? value) =>
        value is { Length: 9 } && value[0] != '0' && value.All(char.IsAsciiDigit);

    public static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F');

    public static bool IsChallengeRequest(DeviceDirectoryChallengeRequest request) =>
        request.PublicKey is { Length: > 0 and <= 160 } && Enum.IsDefined(request.Operation) &&
        (request.Operation == DeviceDirectoryOperation.Register ? IsHash(request.HostFingerprint) : request.HostFingerprint is null);

    public static byte[] Sign(ECDsa key, DeviceDirectoryChallenge challenge, DeviceDirectoryChallengeRequest request) =>
        key.SignData(Transcript(challenge, request), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public static bool Verify(ECDsa key, DeviceDirectoryChallenge challenge, DeviceDirectoryChallengeRequest request, byte[] signature) =>
        signature.Length == 64 && key.VerifyData(Transcript(challenge, request), signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private static byte[] Transcript(DeviceDirectoryChallenge challenge, DeviceDirectoryChallengeRequest request)
    {
        if (challenge.ServerId == Guid.Empty || !IsHash(challenge.Nonce) || !IsChallengeRequest(request))
            throw new CryptographicException("Invalid directory challenge");
        return Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"RelaxDesk device directory v1\n{challenge.ServerId:N}\n{challenge.Nonce}\n{(int)request.Operation}\n{request.PublicKey}\n{request.HostFingerprint}"));
    }
}
