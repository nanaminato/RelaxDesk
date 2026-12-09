using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Protocol;

namespace RelaxDesk.Core.Connection;

public static class HostStatusProtocol
{
    public static readonly Packet Request = new("host-status-v1");
    public static readonly Packet Response = new("host-reachable-v1");

    public static async Task<(bool Reachable, TimeSpan? RoundTrip)> Probe(ConnectionEndpoint endpoint, string? pin,
        CancellationToken cancellation)
    {
        using var socket = new TcpClient();
        await socket.ConnectAsync(endpoint.Address, endpoint.Port, cancellation).ConfigureAwait(false);
        using var tls = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
            certificate is not null && (pin is null ||
                string.Equals(pin, certificate.GetCertHashString(HashAlgorithmName.SHA256), StringComparison.OrdinalIgnoreCase)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = endpoint.Address,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, cancellation).ConfigureAwait(false);
        long started = Stopwatch.GetTimestamp();
        await Wire.Write(tls, Request, cancellation).ConfigureAwait(false);
        Packet reply;
        try { reply = await Wire.Read(tls, cancellation, 1024).ConfigureAwait(false); }
        catch (Exception error) when (error is EndOfStreamException or InvalidDataException or System.Text.Json.JsonException)
        { return (false, null); }
        if (reply == Response) return (true, Stopwatch.GetElapsedTime(started));
        return (pin is not null && reply == new Packet(FullControlProtocol.UpdateRequired), null);
    }
}
