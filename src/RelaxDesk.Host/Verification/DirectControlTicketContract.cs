using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transfers;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Media;
using RelaxDesk.Host.Session;
using RelaxDesk.Windows.Display;

namespace RelaxDesk.Host.Verification;

internal static class DirectControlTicketContract
{
    public static async Task Run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        using var certificate = SessionCertificate.Create();
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var router = new AttachmentRouter();
        var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15));
        using var slot = router.Register(DirectControlMigration.BindKind, ticket);
        var binding = new Packet(DirectControlMigration.BindKind, 1, Text: ticket.Value);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;

        if (await Route(binding with { Sequence = 2 }) ||
            await Route(binding with { Kind = FileRecoveryProtocol.BindKind }))
            throw new InvalidOperationException("A malformed or wrong-channel binding occupied the control slot");
        if (!await Route(binding))
            throw new InvalidOperationException("The valid direct control binding was rejected");
        using var incoming = await slot.Read(ct);
        if (!ticket.Consume(incoming.First.Text, DateTimeOffset.UtcNow))
            throw new InvalidOperationException("The valid direct control ticket did not bind");
        if (await Route(binding))
            throw new InvalidOperationException("The control attachment slot accepted a duplicate binding");
        slot.Detach();
        if (await Route(binding) || ticket.Consume(binding.Text, DateTimeOffset.UtcNow))
            throw new InvalidOperationException("The consumed direct control ticket was reusable");

        Console.WriteLine("PASS pinned TLS direct control attachment rejects malformed, wrong-channel and replayed bindings");

        var layout = new DisplaySessionInfo(
            [new("main", new(0, 0, 3840, 2160), 0, 96, 96, true, false, new string('A', 64)),
             new("left", new(-3840, 0, 3840, 2160), 0, 96, 96, false, false, new string('B', 64))],
            ["main"], "main", 7);
        var selected = WindowsDisplaySelection.ForSharing(layout.Displays, "all", out bool independentOnly);
        var grants = new HostDisplaySession(selected, independentOnly: independentOnly).Switch.Snapshot;
        if (!independentOnly || selected.Device != "main" || grants.Selected != "main" ||
            grants.Allowed is not ["main", "left"] || DisplayWindowLayout.CalculateIndependent(grants).Length != 2)
            throw new InvalidOperationException("Oversized display union hid individually eligible displays");
        var single = WindowsDisplaySelection.ForSharing(layout.Displays, "main", out bool singleIndependent);
        if (singleIndependent || new HostDisplaySession(single).Switch.Snapshot.Allowed is not ["main"])
            throw new InvalidOperationException("Explicit single-display sharing expanded the grant");
        Console.WriteLine("PASS dual 4K sharing grants both displays with a primary preview and preserves explicit single-display grants");
        var displayTicket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(15));
        var displayBinding = DisplayVideoChannel.AttachmentBinding(displayTicket.Value, "main", 7);
        using var displaySlot = router.RegisterDisplayVideo(displayTicket, layout, "main");
        if (await Route(displayBinding with { DisplayId = "left" }) ||
            await Route(displayBinding with { DisplayGeneration = 6 }) ||
            await Route(displayBinding with { Width = 3840 }) ||
            await Route(displayBinding with { Kind = "media-v2" }))
            throw new InvalidOperationException("An invalid display attachment consumed the reserved slot");
        if (!await Route(displayBinding) || (await displaySlot.Read(ct)).First != displayBinding || await Route(displayBinding))
            throw new InvalidOperationException("Valid display attachment was refused or could be replayed");
        var expired = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(-1));
        using var expiredSlot = router.RegisterDisplayVideo(expired, layout, "main");
        if (await Route(DisplayVideoChannel.AttachmentBinding(expired.Value, "main", 7)))
            throw new InvalidOperationException("An expired display ticket was accepted");
        Console.WriteLine("PASS pinned TLS display attachments enforce channel, display grant, generation, expiry and single use");

        async Task<bool> Route(Packet packet)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(endpoint, ct);
            var connection = await listener.AcceptTcpClientAsync(ct);
            // The router owns the receiving stream on both admission and rejection.
            var route = router.RouteStream(connection.GetStream(), packet.Kind, certificate, ct);
            using var tls = new SslStream(client.GetStream(), false, (_, offered, _, _) =>
                offered?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, ct);
            await Wire.Write(tls, packet, ct);
            return await route;
        }
    }
}
