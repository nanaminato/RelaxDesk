using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Windows.Verification;

internal static class GuestDirectChecks
{
    public static async Task Run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        using var certificate = SessionCertificate.CreateWithPkcs12(out var pfx, out var password);
        WindowsQuicDatagrams host;
        try
        {
            host = WindowsQuicDatagrams.ReadTlsProvider() == QuicTlsProvider.OpenSsl
                ? WindowsQuicDatagrams.ListenWithPkcs12(IPAddress.Loopback, certificate, pfx, password)
                : WindowsQuicDatagrams.Listen(IPAddress.Loopback, certificate);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            CryptographicOperations.ZeroMemory(password);
        }
        using var endpoint = host;
        using var hostIce = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, new(IPAddress.Loopback, host.Port), null, 3478, "127.0.0.1");
        using var viewerIce = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, null, null, 3478, "127.0.0.1");
        var descriptions = await Task.WhenAll(hostIce.Gather(ct), viewerIce.Gather(ct));
        var nominated = await Task.WhenAll(hostIce.Nominate(descriptions[1]!, ct), viewerIce.Nominate(descriptions[0]!, ct));
        if (nominated.Any(result => !result)) throw new IOException("Local guest ICE failed");
        using var viewer = WindowsQuicDatagrams.Connect(viewerIce.LocalProxy, certificate);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var inner = SessionCertificate.Create();
        var pin = inner.GetCertHashString(HashAlgorithmName.SHA256);
        var binding = new GuestBinding(DeviceIdentity.Export(key), pin, RandomNumberGenerator.GetBytes(32), certificate.RawData);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = GuestDirectHost.ServeStreams(host, (IPEndPoint)listener.LocalEndpoint, binding, ct);
        await viewer.WaitForBudget(ct);
        using var control = await viewer.OpenReliableStream(ct);
        await GuestDirectTransport.Prove(control, key, binding, SessionStreamKind.Control, ct);
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        using var receiving = new SslStream(tcp.GetStream());
        using var sending = new SslStream(control, true, (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == pin);
        await Task.WhenAll(receiving.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = inner }, ct),
            sending.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, ct));
        byte[] payload = RandomNumberGenerator.GetBytes(8192), result = new byte[payload.Length];
        await sending.WriteAsync(payload, ct);
        await receiving.ReadExactlyAsync(result, ct);
        if (!payload.SequenceEqual(result)) throw new InvalidDataException("Guest control mismatch");
        using var video = await viewer.OpenReliableStream(ct);
        await GuestDirectTransport.Prove(video, key, binding, SessionStreamKind.Video, ct);
        using var attachment = await listener.AcceptTcpClientAsync(ct);
        await attachment.GetStream().WriteAsync(payload, ct);
        Array.Clear(result);
        await video.ReadExactlyAsync(result, ct);
        if (!payload.SequenceEqual(result)) throw new InvalidDataException("Guest attachment mismatch");
        // Verify the same deployed native pair can carry a datagram while
        // the guest's reliable streams are still alive.
        byte[] marker = RandomNumberGenerator.GetBytes(96);
        await host.SendAsync(marker, ct);
        if (!(await viewer.ReceiveAsync(ct)).Span.SequenceEqual(marker))
            throw new InvalidDataException("QUIC datagram mismatch through ICE");
        await deadline.CancelAsync();
        try { await serving; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        Console.WriteLine("PASS guest loopback libjuice + QUIC, signed stream binding, pinned Host TLS independent attachment and datagram");
    }
}
