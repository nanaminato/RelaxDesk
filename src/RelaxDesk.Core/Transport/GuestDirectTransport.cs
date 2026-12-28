using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Core.Transport;

// Reliable QUIC streams carry the normal end-to-end Host TLS protocol.
// The guest transport never constructs a DeviceRelayTransport.
public sealed class GuestDirectTransport : ISessionTransport, IDisposable
{
    private readonly ECDsa _key;
    private readonly IIceVideoPath _ice;
    private readonly IQuicDatagrams _quic;
    private readonly GuestBinding _binding;
    internal string HostFingerprint => _binding.HostFingerprint;

    private GuestDirectTransport(ECDsa key, IIceVideoPath ice, IQuicDatagrams quic, GuestBinding binding)
        => (_key, _ice, _quic, _binding) = (key, ice, quic, binding);

    public static async Task<GuestDirectTransport> Connect(DeviceRelayTarget target, CancellationToken ct,
        Func<IPEndPoint, X509Certificate2, IQuicDatagrams> connect, string? stunHost = null)
    {
        var ice = LibjuiceIceVideoPath.TryOpen(AddressFamilyPreference.PreferIPv6, stunOverride: stunHost) ?? throw new IOException("Guest ICE unavailable");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var binding = await GuestSignalClient.Connect(target, key, ice, ct).ConfigureAwait(false);
            using var certificate = X509CertificateLoader.LoadCertificate(binding.TransportCertificate);
            var quic = connect(ice.LocalProxy, certificate);
            try
            {
                if (quic is not IQuicReliableStreams) throw new IOException("Guest reliable streams unavailable");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                await quic.WaitForBudget(deadline.Token).ConfigureAwait(false);
                return new(key, ice, quic, binding);
            }
            catch { quic.Dispose(); throw; }
        }
        catch { key.Dispose(); ice.Dispose(); throw; }
    }

    public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var stream = await ((IQuicReliableStreams)_quic).OpenReliableStream(ct, kind == SessionStreamKind.Control ? ushort.MaxValue : null)
            .ConfigureAwait(false);
        try
        {
            await Prove(stream, _key, _binding, kind, ct).ConfigureAwait(false);
            return new(stream);
        }
        catch { stream.Dispose(); throw; }
    }

    internal static async Task Prove(Stream stream, ECDsa key, GuestBinding binding, SessionStreamKind kind, CancellationToken ct)
    {
        await stream.WriteAsync(new byte[] { (byte)kind }, ct).ConfigureAwait(false);
        byte[] nonce = new byte[32];
        await stream.ReadExactlyAsync(nonce, ct).ConfigureAwait(false);
        byte[] proof;
        lock (key) proof = GuestSignal.Sign(key, StreamDigest(binding, kind, nonce));
        await stream.WriteAsync(proof, ct).ConfigureAwait(false);
    }

    internal static byte[] StreamDigest(GuestBinding binding, SessionStreamKind kind, byte[] nonce) =>
        SHA256.HashData([.. binding.Transcript, (byte)kind, .. nonce]);

    public void Dispose()
    {
        _quic.Dispose();
        _ice.Dispose();
        _key.Dispose();
    }
}
