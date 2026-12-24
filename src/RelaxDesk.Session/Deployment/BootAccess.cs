using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using System.Text.Json.Serialization;

namespace RelaxDesk.Session.Deployment;

// Only public binding data goes into the user-readable installation receipt.
public sealed record AccessDevice(string Fingerprint, DateTimeOffset? Expires = null)
{
    public bool Active(DateTimeOffset now) => Expires is null || Expires > now;
}

public sealed record BootAccess(Guid Id, string Address, int Port, string Device, string Pin,
    AccessDevice[]? Devices = null, bool SignIn = true, bool LockScreen = true,
    bool Restore = true, bool Reconnect = true, DeviceRelayTarget? Relay = null)
{
    public const int Limit = 12;
    [JsonIgnore] public AccessDevice[] Members => Devices ?? [new(Device)];
    public bool Includes(string fingerprint) => Members.Any(d => d.Fingerprint == fingerprint);
    public bool Allows(string fingerprint) => Members.Any(d => d.Fingerprint == fingerprint && d.Active(DateTimeOffset.UtcNow));
    public bool HasActiveDevice() => Members.Any(d => d.Active(DateTimeOffset.UtcNow));
    public bool SamePolicy(BootAccess? other) => other is not null &&
        (this with { Devices = null }) == (other with { Devices = null }) && Members.SequenceEqual(other.Members);
    [JsonIgnore] public bool Valid => Id != Guid.Empty && Port is >= 1024 and <= 65535 &&
        Address is { Length: > 0 and <= 64 } && !Address.Any(char.IsControl) && HostListenAddress.TryParseSelection(Address, out _, out _) &&
        ServiceFilePolicy.ValidFingerprint(Device) && ServiceFilePolicy.ValidFingerprint(Pin) &&
        Members is { Length: > 0 and <= Limit } && Members.All(d => d is not null && ServiceFilePolicy.ValidFingerprint(d.Fingerprint)) &&
        Members[0].Fingerprint == Device && Members.DistinctBy(d => d.Fingerprint).Count() == Members.Length &&
        (SignIn || LockScreen || Restore) && (!Reconnect || SignIn && Restore) &&
        (Relay is null || SignIn && Relay.Directory is { ServerId: var id, Origin: { IsAbsoluteUri: true } origin } &&
            id != Guid.Empty && origin.AbsoluteUri.Length <= 320 && DeviceDirectorySettings.ParseOrigin(origin.AbsoluteUri) is not null &&
            (Relay.Directory.CertificateSha256 is null || DeviceDirectoryProtocol.IsHash(Relay.Directory.CertificateSha256)) &&
            DeviceDirectoryProtocol.IsDeviceId(Relay.DeviceId) && Relay.HostFingerprint == Pin);

    public static string ReadExistingPin()
    {
        using var key = CngKey.Open("RelaxDesk.PasswordServer.v1", CngProvider.MicrosoftSoftwareKeyStorageProvider);
        using var rsa = new RSACng(key);
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                if (certificate.Subject != "CN=RelaxDesk Password Server" || certificate.NotAfter <= DateTime.Now.AddDays(1)) continue;
                using var publicKey = certificate.GetRSAPublicKey();
                if (publicKey is not null && publicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(rsa.ExportSubjectPublicKeyInfo()))
                    return certificate.GetCertHashString(HashAlgorithmName.SHA256);
            }
        }
        throw new InvalidDataException("Start sharing to provision a certificate");
    }

    public static (BootAccess Access, byte[] Envelope) Create(BootAccess profile, PasswordVerifier verifier, Func<ECDsa> directoryIdentity)
    {
        string pin = profile.Pin;
        var trust = DeviceTrustStore.CurrentUser();
        if (!profile.Valid || !verifier.IsValid || !profile.HasActiveDevice() || profile.Members.Any(d => !trust.IsTrusted(d.Fingerprint)))
            throw new InvalidDataException("Trusted device and login required");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        using var certificate = store.Certificates.Single(c => c.Subject == "CN=RelaxDesk Password Server" &&
            c.GetCertHashString(HashAlgorithmName.SHA256) == pin && c.NotAfter > DateTime.Now.AddDays(1));
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
        using var key = CngKey.Open("RelaxDesk.PasswordServer.v1", CngProvider.MicrosoftSoftwareKeyStorageProvider);
        using var rsa = new RSACng(key);
        using var paired = publicCertificate.CopyWithPrivateKey(rsa);
        DirectoryDelegation? delegation = null;
        using var agent = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (profile.Relay is { } relay)
        {
            using var host = directoryIdentity();
            delegation = DirectoryDelegation.Issue(relay.Directory.ServerId, host, agent, pin);
        }
        byte[] pfx = paired.Export(X509ContentType.Pfx);
        byte[]? relayKey = null;
        try
        {
            if (delegation is not null) relayKey = agent.ExportPkcs8PrivateKey();
            var secrets = new BootCredentials(profile.Id, verifier, pfx, delegation, relayKey);
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(secrets);
            try
            {
                return (profile, SystemEnvelope.Protect(data));
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            if (relayKey is not null) CryptographicOperations.ZeroMemory(relayKey);
        }
    }
}

internal sealed record BootCredentials(Guid Id, PasswordVerifier Verifier, byte[] Certificate,
    DirectoryDelegation? Delegation = null, byte[]? RelayKey = null)
{
    public override string ToString() => "Boot credentials [redacted]";
}

// Machine encryption requires a separate SYSTEM/admin-only file. Never grant receipt readers access.
internal static class SystemEnvelope
{
    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptCreateProtectionDescriptor(string rule, uint flags, out nint descriptor);
    [DllImport("ncrypt.dll")]
    private static extern int NCryptCloseProtectionDescriptor(nint descriptor);
    [DllImport("ncrypt.dll")]
    private static extern int NCryptProtectSecret(nint descriptor, uint flags, byte[] data, int size,
        nint allocator, nint window, out nint result, out int length);
    [DllImport("ncrypt.dll")]
    private static extern int NCryptUnprotectSecret(nint descriptor, uint flags, byte[] data, int size,
        nint allocator, nint window, out nint result, out int length);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    internal static byte[] Protect(byte[] data)
    {
        Check(NCryptCreateProtectionDescriptor("LOCAL=machine", 0, out var descriptor));
        try { return Transform(descriptor, data); }
        finally { NCryptCloseProtectionDescriptor(descriptor); }
    }

    internal static byte[] Open(byte[] data) => Transform(0, data);

    private static byte[] Transform(nint descriptor, byte[] data)
    {
        const uint silent = 0x40;
        nint output;
        int length;
        Check(descriptor == 0
            ? NCryptUnprotectSecret(0, silent, data, data.Length, 0, 0, out output, out length)
            : NCryptProtectSecret(descriptor, silent, data, data.Length, 0, 0, out output, out length));
        try
        {
            if (length is <= 0 or > 16384) throw new CryptographicException();
            byte[] result = new byte[length];
            Marshal.Copy(output, result, 0, length);
            if (descriptor == 0) Marshal.Copy(new byte[length], 0, output, length);
            return result;
        }
        finally { LocalFree(output); }
    }

    private static void Check(int code)
    {
        if (code != 0) throw new CryptographicException(code);
    }
}
