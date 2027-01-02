using System.Security.Cryptography;
using System.Text;

namespace RelaxDesk.Core.Rendezvous;

public enum DeviceDirectoryOperation { Register, Heartbeat, Revoke, RelayHost }

public sealed record DeviceDirectoryChallengeRequest(DeviceDirectoryOperation Operation, string PublicKey, string? HostFingerprint = null);
public sealed record DeviceDirectoryChallenge(Guid ServerId, string Nonce);
public sealed record DeviceDirectoryProof(string Nonce, byte[] Signature,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DirectoryDelegation? Delegation = null);

// An enrolled host delegates existing presence and relay only. No registration,
// certificate changes, guest signalling, viewer rights or revocation rights.
public sealed record DirectoryDelegation(string Owner, string Agent, string Pin, byte[] Signature)
{
    private static byte[] Statement(Guid server, string owner, string agent, string pin) =>
        Encoding.ASCII.GetBytes($"RelaxDesk sign-in relay v1\n{server:N}\n{owner}\n{agent}\n{pin}");

    public static DirectoryDelegation Issue(Guid server, ECDsa host, ECDsa agent, string pin)
    {
        string ownerKey = Connection.DeviceIdentity.Export(host);
        string agentKey = Connection.DeviceIdentity.Export(agent);
        return new(ownerKey, agentKey, pin, host.SignData(Statement(server, ownerKey, agentKey, pin), HashAlgorithmName.SHA256));
    }

    public bool Verify(Guid server, ECDsa owner, DeviceDirectoryChallengeRequest request, DeviceDirectoryProof proof)
    {
        if (request.Operation is not (DeviceDirectoryOperation.Heartbeat or DeviceDirectoryOperation.RelayHost)
            || Owner != request.PublicKey || Agent is not { Length: > 0 and <= 160 } ||
            Signature is not { Length: 64 } || !DeviceDirectoryProtocol.IsHash(Pin) ||
            !owner.VerifyData(Statement(server, Owner, Agent, Pin), Signature, HashAlgorithmName.SHA256)) return false;
        try
        {
            using var agent = Connection.DeviceIdentity.Import(Agent);
            return DeviceDirectoryProtocol.Verify(agent, new(server, proof.Nonce), request, proof.Signature);
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException) { return false; }
    }
}
public sealed record DeviceDirectoryRegistration(string DeviceId, string? RelayToken = null, string? HostFingerprint = null);
public sealed record DeviceDirectoryLookup(string DeviceId);
public sealed record DeviceDirectoryEntry(string DeviceId, string PublicKey, string HostFingerprint);
public sealed record DeviceDirectoryLookupResult(Guid ServerId, DeviceDirectoryEntry? Entry);
public sealed record DeviceDirectoryServer(Guid ServerId, bool SignInRelay = false);

public static class DeviceDirectoryProtocol
{
    public static bool IsDeviceId(string? value) =>
        value is { Length: 9 } && value[0] != '0' && value.All(char.IsAsciiDigit);

    public static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F');

    public static bool IsChallengeRequest(DeviceDirectoryChallengeRequest request) =>
        request.PublicKey is { Length: > 0 and <= 160 } && Enum.IsDefined(request.Operation) &&
        (request.Operation switch
        {
            DeviceDirectoryOperation.Register => IsHash(request.HostFingerprint),
            DeviceDirectoryOperation.Heartbeat or DeviceDirectoryOperation.RelayHost =>
                request.HostFingerprint is null || IsHash(request.HostFingerprint),
            _ => request.HostFingerprint is null
        });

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
