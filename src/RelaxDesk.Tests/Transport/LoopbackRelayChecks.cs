using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core;

static class LoopbackRelayChecks
{
    public static async Task Run()
    {
        int count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            count++;
        }

        // Invalid endpoints never start a listener.
        foreach (var (port, listen) in new[] { (0, 0), (65536, 0), (3389, -1), (3389, 65536) })
        {
            bool rejected = false;
            try { await using var invalid = LoopbackTcpRelay.Start(port, listen); }
            catch (ArgumentOutOfRangeException) { rejected = true; }
            Check(rejected, $"invalid relay endpoint accepted: {port}/{listen}");
        }

        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start(4);
        int echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        using var echoStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var echoServer = Echo(echo, echoStop.Token);
        if (Socket.OSSupportsIPv6)
        {
            using var selected = await DirectTcpSessionTransport.RaceFamilies([[IPAddress.IPv6Loopback], [IPAddress.Loopback]],
                echoPort, echoStop.Token);
            Check(((IPEndPoint)selected.Client.RemoteEndPoint!).Address.Equals(IPAddress.Loopback),
                "IPv4 direct candidate was not selected when IPv6 was unavailable");
        }
        var resolved = await DirectTcpSessionTransport.Instance.OpenAsync("localhost", echoPort, SessionStreamKind.Control, echoStop.Token);
        using (resolved.Stream)
            Check(resolved.DirectPeerAddress?.Equals(IPAddress.Loopback) == true, "Direct transport lost the selected peer address");

        using (var correct = new TcpListener(IPAddress.Loopback, 0))
        using (var impostor = new TcpListener(IPAddress.Loopback, 0))
        using (var directDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        using (var certificate = SessionCertificate.Create())
        using (var wrongCertificate = SessionCertificate.Create())
        {
            correct.Start();
            impostor.Start();
            using var offer = new MemoryStream();
            await DirectTcpCandidates.Send(offer, (IPEndPoint)correct.LocalEndpoint, false, directDeadline.Token);
            offer.Position = 0;
            var configured = await DirectTcpCandidates.Receive(offer, directDeadline.Token);
            Check(configured.SequenceEqual([(IPEndPoint)correct.LocalEndpoint]), "Direct TCP candidate did not round-trip");

            using var mappedOffer = new MemoryStream();
            await DirectTcpCandidates.Send(mappedOffer, (IPEndPoint)correct.LocalEndpoint, false, directDeadline.Token,
                "203.0.113.24:443, [2001:db8::24]:8443, 203.0.113.24:443, 127.0.0.1:1, 224.0.0.1:1, example.test:443",
                [IPEndPoint.Parse("203.0.113.24:443"), IPEndPoint.Parse("203.0.113.25:9443")]);
            mappedOffer.Position = 0;
            var mapped = await DirectTcpCandidates.Receive(mappedOffer, directDeadline.Token);
            Check(mapped.SequenceEqual([IPEndPoint.Parse("203.0.113.24:443"), IPEndPoint.Parse("[2001:db8::24]:8443"),
                IPEndPoint.Parse("203.0.113.25:9443"), .. configured]),
                "Mapped TCP endpoints lost external ports, duplicated candidates, or displaced the LAN candidate");

            string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            Task wrong = Serve(impostor, wrongCertificate, 17);
            using (var rejected = (await DirectTcpCandidates.Probe([(IPEndPoint)impostor.LocalEndpoint], pin, directDeadline.Token))?.Stream)
                Check(rejected is null, "Unpinned direct candidate prevented Relay fallback");
            await wrong;

            wrong = Serve(impostor, wrongCertificate, 17);
            Task right = Serve(correct, certificate, 42);
            var chosen = await DirectTcpCandidates.Probe([(IPEndPoint)impostor.LocalEndpoint, .. configured], pin, directDeadline.Token);
            using (var pinned = chosen?.Stream)
            {
                byte[] marker = new byte[1];
                if (pinned is not null) await pinned.ReadExactlyAsync(marker, directDeadline.Token);
                Check(marker[0] == 42 && chosen!.ConnectRtt > TimeSpan.Zero, "Direct candidate race lost the approved Host certificate or TCP timing");
            }
            await Task.WhenAll(wrong, right);

            async Task Serve(TcpListener listener, System.Security.Cryptography.X509Certificates.X509Certificate2 tlsCertificate, byte marker)
            {
                using var peer = await listener.AcceptTcpClientAsync(directDeadline.Token);
                using var tls = new SslStream(peer.GetStream());
                try
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = tlsCertificate }, directDeadline.Token);
                    await tls.WriteAsync(new byte[] { marker }, directDeadline.Token);
                }
                catch (Exception error) when (marker == 17 && error is IOException or System.Security.Authentication.AuthenticationException) { }
            }
        }

        var tcpRtt = TimeSpan.FromMilliseconds(5);
        Check(DirectTcpCandidates.PreferTcp(tcpRtt, new(50_000, 0, 0, 0, 0)) &&
            !DirectTcpCandidates.PreferTcp(tcpRtt, new(9_000, 0, 0, 0, 0)) &&
            !DirectTcpCandidates.PreferTcp(tcpRtt, new(0, 0, 0, 0, 0)) &&
            !DirectTcpCandidates.PreferTcp(tcpRtt, null), "Video path ranking did not account for missing or close RTT measurements");

        using (var rankDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        using (var slowTransport = new MemoryStream())
        using (var fastTransport = new MemoryStream())
        {
            var slow = new DirectTcpCandidates.VerifiedPath(new SslStream(slowTransport), TimeSpan.FromMilliseconds(40));
            var fast = new DirectTcpCandidates.VerifiedPath(new SslStream(fastTransport), tcpRtt);
            var ranked = await DirectTcpCandidates.RankVerified([Task.FromResult<DirectTcpCandidates.VerifiedPath?>(slow),
                Task.FromResult<DirectTcpCandidates.VerifiedPath?>(fast)], rankDeadline, default);
            using var selected = ranked?.Stream;
            Check(ranked == fast && !slowTransport.CanRead && fastTransport.CanRead,
                "TCP ranking kept the first verified connection instead of the lower-RTT candidate");
        }

        await using var relay = LoopbackTcpRelay.Start(echoPort);
        Check(relay.IsListening && relay.ListenPort is > 0 and <= 65535, "relay did not bind a loopback port");
        Check(!relay.ListenPort.Equals(echoPort), "relay reused the target port");
        Check(relay.TargetPort == echoPort, "relay target mismatch");

        using (var client = new TcpClient { NoDelay = true })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(IPAddress.Loopback, relay.ListenPort, deadline.Token);
            using var stream = client.GetStream();
            byte[] payload = [1, 2, 3, 4, 5, 0, 255, 128];
            await stream.WriteAsync(payload, deadline.Token);
            byte[] response = new byte[payload.Length];
            int read = 0;
            while (read < response.Length)
            {
                int chunk = await stream.ReadAsync(response.AsMemory(read), deadline.Token);
                if (chunk == 0) break;
                read += chunk;
            }
            Check(read == payload.Length && response.AsSpan().SequenceEqual(payload), "relay did not forward bytes");
            relay.StopAccepting();
            Check(!relay.IsListening, "sealed relay still reports listening");
            using var reconnect = new TcpClient();
            bool reconnectRefused = false;
            try { await reconnect.ConnectAsync(IPAddress.Loopback, relay.ListenPort, deadline.Token); }
            catch (SocketException) { reconnectRefused = true; }
            Check(reconnectRefused, "sealed relay accepted a reconnect");
            await stream.WriteAsync(new byte[] { 42 }, deadline.Token);
            Check(await stream.ReadAsync(response.AsMemory(0, 1), deadline.Token) == 1 && response[0] == 42,
                "sealing the relay interrupted the existing transfer");
        }

        // The relay reports exactly one accepted connection and can be disposed independently.
        for (int attempt = 0; attempt < 40 && relay.Accepted == 0; attempt++) await Task.Delay(25);
        Check(relay.Accepted == 1, "relay accepted counter mismatch");

        await relay.DisposeAsync();
        Check(!relay.IsListening, "relay still reports listening after dispose");
        bool refused = false;
        try
        {
            using var client = new TcpClient { NoDelay = true };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(IPAddress.Loopback, relay.ListenPort, deadline.Token);
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException) { refused = true; }
        Check(refused, "relay port still accepts after dispose");

        // The relay remains usable for a second cycle (session reconnect).
        await using (var second = LoopbackTcpRelay.Start(echoPort))
        {
            using var client = new TcpClient { NoDelay = true };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(IPAddress.Loopback, second.ListenPort, deadline.Token);
            using var stream = client.GetStream();
            await stream.WriteAsync("ping"u8.ToArray(), deadline.Token);
            byte[] response = new byte[4];
            int read = 0;
            while (read < 4)
            {
                int chunk = await stream.ReadAsync(response.AsMemory(read), deadline.Token);
                if (chunk == 0) break;
                read += chunk;
            }
            Check(read == 4 && response.AsSpan().SequenceEqual("ping"u8), "second relay cycle failed");
        }

        await echoStop.CancelAsync();
        try { await echoServer; } catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { }
        echo.Stop();

        // Generated connection files must target only the relay's loopback port.
        string file = RdpConnectionFile.Build(13389, 1920, 1080);
        Check(file.Contains("full address:s:127.0.0.1:13389", StringComparison.Ordinal), "rdp file destination");
        Check(file.Contains("authentication level:i:0", StringComparison.Ordinal), "rdp file disables proxy authentication prompts");
        Check(file.Contains("desktopwidth:i:1920", StringComparison.Ordinal) && file.Contains("desktopheight:i:1080", StringComparison.Ordinal), "rdp file resolution");
        Check(!file.Contains("full address:s:127.0.0.1:3389", StringComparison.Ordinal), "rdp file must not use the blocked loopback port");
        Console.WriteLine($"PASS {count} loopback relay and RDP connection file checks");
    }

    static async Task Echo(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(token); }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    using var stream = client.GetStream();
                    byte[] buffer = new byte[4096];
                    try
                    {
                        while (true)
                        {
                            int read = await stream.ReadAsync(buffer, token);
                            if (read == 0) return;
                            await stream.WriteAsync(buffer.AsMemory(0, read), token);
                        }
                    }
                    catch (Exception error) when (error is OperationCanceledException or IOException or SocketException) { }
                }
            }, CancellationToken.None);
        }
    }
}
