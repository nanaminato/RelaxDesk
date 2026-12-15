using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RelaxDesk.Core.Rendezvous;

public sealed record DirectoryCertificate(string Sha256, DateTime NotBefore, DateTime NotAfter);

internal static class DeviceDirectoryTls
{
    internal static SocketsHttpHandler Handler(DeviceDirectorySettings settings, Action<DirectoryCertificate>? offer = null) =>
        Handler(settings.UseSystemProxy, settings.CertificateSha256, offer);

    internal static SocketsHttpHandler Handler(bool useProxy, string? pin, Action<DirectoryCertificate>? offer)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = useProxy };
        if (pin is not null || offer is not null)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
            {
                if (errors == SslPolicyErrors.None && pin is null) return true;
                if (certificate is null || chain is null ||
                    (errors != SslPolicyErrors.None && (errors != SslPolicyErrors.RemoteCertificateChainErrors ||
                    chain.ChainStatus.Length == 0 || chain.ChainStatus.Any(status =>
                        (status.Status & ~(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0))))
                    return false;

                using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                var now = DateTime.UtcNow;
                if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime()) return false;
                var hash = leaf.GetCertHashString(HashAlgorithmName.SHA256);
                if (string.Equals(hash, pin, StringComparison.Ordinal)) return true;
                offer?.Invoke(new(hash, leaf.NotBefore, leaf.NotAfter));
                return false;
            };
        return handler;
    }
}
