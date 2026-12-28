using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RelaxDesk.Core.Connection;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Host.Session;

internal sealed class HostMediaIdentity : IDisposable
{
    private readonly byte[]? _pkcs12;
    private readonly byte[]? _password;

    private readonly (int First, int Last) _mediaPorts;

    public HostMediaIdentity(bool persistent = false, (int First, int Last) mediaPorts = default, byte? mediaDscp = null)
    {
        _mediaPorts = mediaPorts;
        MediaDscp = mediaDscp;
        if (persistent)
        {
            Certificate = OpenPersistentCertificate();
            if (WindowsQuicDatagrams.ReadTlsProvider() == QuicTlsProvider.OpenSsl)
            {
                string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                _password = Encoding.ASCII.GetBytes(secret + '\0');
                _pkcs12 = Certificate.Export(X509ContentType.Pfx, secret);
            }
            return;
        }
        Certificate = WindowsQuicDatagrams.ReadTlsProvider() == QuicTlsProvider.OpenSsl
            ? SessionCertificate.CreateWithPkcs12(out _pkcs12, out _password)
            : SessionCertificate.Create();
    }

    private static X509Certificate2 OpenPersistentCertificate()
    {
        const string keyName = "RelaxDesk.PasswordServer.v1";
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        var parameters = new CngKeyCreationParameters
        {
            Provider = provider, KeyUsage = CngKeyUsages.Signing, ExportPolicy = CngExportPolicies.AllowExport
        };
        using var key = CngKey.Exists(keyName, provider)
            ? CngKey.Open(keyName, provider) : CngKey.Create(CngAlgorithm.Rsa, keyName, parameters);
        using var rsa = new RSACng(key);
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                if (certificate.Subject != "CN=RelaxDesk Password Server" || certificate.NotAfter <= DateTime.Now.AddDays(1))
                    continue;
                using var publicKey = certificate.GetRSAPublicKey();
                if (publicKey is null || !publicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(rsa.ExportSubjectPublicKeyInfo()))
                    continue;
                using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
                return publicCertificate.CopyWithPrivateKey(rsa);
            }
        }
        var request = new CertificateRequest("CN=RelaxDesk Password Server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var current = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2));
        using var publicOnly = X509CertificateLoader.LoadCertificate(current.RawData);
        store.Add(publicOnly);
        return publicOnly.CopyWithPrivateKey(rsa);
    }

    public X509Certificate2 Certificate { get; }
    public byte? MediaDscp { get; }

    public WindowsQuicDatagrams ListenRelay() => _pkcs12 is null
        ? WindowsQuicDatagrams.ListenRelay(Certificate)
        : WindowsQuicDatagrams.ListenWithPkcs12(IPAddress.Loopback, Certificate, _pkcs12, _password!, relay: true);

    public WindowsQuicDatagrams Listen(IPAddress address)
    {
        const int addressInUse = unchecked((int)0x80072740);
        for (int port = _mediaPorts.First; ; port++)
        {
            try
            {
                return _pkcs12 is null
                    ? WindowsQuicDatagrams.Listen(address, Certificate, port)
                    : WindowsQuicDatagrams.ListenWithPkcs12(address, Certificate, _pkcs12, _password!, port);
            }
            catch (IOException error) when (port < _mediaPorts.Last &&
                error.Data["QuicStatus"] is int status && status == addressInUse) { }
        }
    }

    public void Dispose()
    {
        if (_pkcs12 is not null) CryptographicOperations.ZeroMemory(_pkcs12);
        if (_password is not null) CryptographicOperations.ZeroMemory(_password);
        Certificate.Dispose();
    }
}
