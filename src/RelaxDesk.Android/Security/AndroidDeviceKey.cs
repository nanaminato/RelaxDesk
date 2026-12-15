using System.Security.Cryptography;
using Android.Security.Keystore;
using Java.Security;
using Java.Security.Spec;

namespace RelaxDesk.Mobile;

internal sealed class AndroidDeviceKey : ProviderDeviceKey
{
    const string Provider = "AndroidKeyStore";
    // Reserved for the offline probe. Production pairing/key-reset policy is
    // deliberately not coupled to this alias; never replace an existing key here.
    const string Alias = "relaxdesk.viewer.probe.device-p256.v1";
    static readonly object KeyStoreGate = new();
    IPrivateKey? privateKey;

    AndroidDeviceKey(byte[] publicKey, IPrivateKey privateKey) : base(publicKey) => this.privateKey = privateKey;

    internal static AndroidDeviceKey OpenProbeKey() => Open(Alias);

    internal static AndroidDeviceKey OpenViewer(RelaxDesk.Core.Rendezvous.DeviceDirectorySettings settings) =>
        Open(RelaxDesk.Core.Rendezvous.ViewerAccess.KeyName(settings));

    static AndroidDeviceKey Open(string alias)
    {
        lock (KeyStoreGate)
        {
            using var store = KeyStore.GetInstance(Provider)!;
            store.Load(null);
            if (!store.ContainsAlias(alias))
            {
                using var generator = KeyPairGenerator.GetInstance(KeyProperties.KeyAlgorithmEc, Provider)!;
                using var curve = new ECGenParameterSpec("secp256r1");
                using var builder = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Sign);
                builder.SetAlgorithmParameterSpec(curve);
                builder.SetDigests(KeyProperties.DigestSha256);
                using var spec = builder.Build();
                generator.Initialize(spec);
                using var generated = generator.GenerateKeyPair();
            }

            // GetKey is declared as java.security.Key and the .NET Android
            // binding can wrap it as IKey only. Ask for the typed private-key
            // entry so JNI wraps the handle as IPrivateKey without exporting it.
            using var entry = store.GetEntry(alias, null);
            if (entry is not KeyStore.PrivateKeyEntry privateEntry)
                throw new CryptographicException("Device signing entry is unavailable.");
            using var cert = privateEntry.Certificate;
            using var peer = cert?.PublicKey;
            byte[] spki = peer?.GetEncoded() ?? throw new CryptographicException("Device public key is unavailable.");
            var signingKey = privateEntry.PrivateKey ?? throw new CryptographicException("Device signing key is unavailable.");
            try
            {
                // Do not attempt a private-key export, or silently substitute
                // a software-managed key if this alias fails.
                return new AndroidDeviceKey(spki, signingKey);
            }
            catch { signingKey.Dispose(); throw; }
        }
    }

    protected override byte[] SignSha256Der(byte[] transcript)
    {
        var key = privateKey ?? throw new ObjectDisposedException(nameof(AndroidDeviceKey));
        using var signature = Signature.GetInstance("SHA256withECDSA")!;
        signature.InitSign(key);
        signature.Update(transcript);
        return signature.Sign() ?? throw new CryptographicException("Device proof signing failed.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            privateKey?.Dispose();
            privateKey = null;
        }
        base.Dispose(disposing);
    }
}
