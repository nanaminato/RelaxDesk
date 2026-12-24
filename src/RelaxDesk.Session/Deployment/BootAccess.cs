using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RelaxDesk.Core.Connection;

namespace RelaxDesk.Session.Deployment;

// Only public binding data goes into the user-readable installation receipt.
public sealed record BootAccess(Guid Id, string Address, int Port, string Device, string Pin)
{
    public bool Valid => Id != Guid.Empty && Port is >= 1024 and <= 65535 &&
        Address is { Length: > 0 and <= 64 } && !Address.Any(char.IsControl) && HostListenAddress.TryParseSelection(Address, out _, out _) &&
        ServiceFilePolicy.ValidFingerprint(Device) && ServiceFilePolicy.ValidFingerprint(Pin);

    public static (BootAccess Access, byte[] Envelope) Create(string address, int port, string device, string pin, PasswordVerifier verifier)
    {
        if (!verifier.IsValid || !DeviceTrustStore.CurrentUser().IsTrusted(device))
            throw new InvalidDataException("Trusted device and login required");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        using var certificate = store.Certificates.Single(c => c.Subject == "CN=RelaxDesk Password Server" &&
            c.GetCertHashString(HashAlgorithmName.SHA256) == pin && c.NotAfter > DateTime.Now.AddDays(1));
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
        using var key = CngKey.Open("RelaxDesk.PasswordServer.v1", CngProvider.MicrosoftSoftwareKeyStorageProvider);
        using var rsa = new RSACng(key);
        using var paired = publicCertificate.CopyWithPrivateKey(rsa);
        var id = Guid.NewGuid();
        byte[] pfx = paired.Export(X509ContentType.Pfx);
        try
        {
            var secrets = new BootCredentials(id, verifier, pfx);
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(secrets);
            try
            {
                var profile = new BootAccess(id, address, port, device, pin);
                return profile.Valid ? (profile, SystemEnvelope.Protect(data)) : throw new InvalidDataException("Invalid startup endpoint");
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
}

internal sealed record BootCredentials(Guid Id, PasswordVerifier Verifier, byte[] Certificate)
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
