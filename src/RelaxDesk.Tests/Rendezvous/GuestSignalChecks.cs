using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Rendezvous;

internal static class GuestSignalChecks
{
    private static string Description(string address) =>
        $"a=ice-ufrag:Test\r\na=ice-pwd:abcdefghijklmnopqrstuv\r\na=candidate:1 1 UDP 100 {address} 4444 typ host\r\na=end-of-candidates\r\n";

    private sealed class TestPath(string local, string peer) : IIceVideoPath
    {
        public IPEndPoint LocalProxy => throw new NotSupportedException();
        public Task<string?> Gather(CancellationToken cancellation) => Task.FromResult<string?>(Description(local));
        public Task<bool> Nominate(string description, CancellationToken cancellation) =>
            Task.FromResult(description == Description(peer));
        public void Dispose() { }
    }

    public static async Task Run(DeviceRelayTarget target, ECDsa host, HttpMessageInvoker sockets, CancellationToken ct)
    {
        foreach (string address in new[] { "127.0.0.1", "192.168.1.1", "100.64.1.2", "::1", "fe80::1", "224.0.0.1", "::ffff:10.0.0.1" })
            if (GuestSignal.PublicDescription(Description(address)) is not null)
                throw new InvalidDataException("Unsafe guest address accepted");
        using var viewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = SessionCertificate.Create();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Synthetic public candidates never reach a UDP socket.
        using var left = new TestPath("8.8.8.8", "1.1.1.1");
        using var right = new TestPath("1.1.1.1", "8.8.8.8");
        try
        {
            await GuestSignalClient.Exchange(target, viewer, left, _ => Task.FromResult(true),
                () => throw new InvalidOperationException("Wrong Host key accepted"), sockets, deadline.Token, certificate.RawData);
            throw new InvalidOperationException("Wrong Host completed");
        }
        catch (Exception e) when (e is WebSocketException or InvalidDataException) { }
        var listening = GuestSignalClient.Exchange(target, host, left, _ => Task.FromResult(true),
            () => ready.SetResult(), sockets, deadline.Token, certificate.RawData);
        await await Task.WhenAny(ready.Task, listening);
        var connecting = GuestSignalClient.Exchange(target, viewer, right, null, null, sockets, deadline.Token);
        var pair = await Task.WhenAll(listening, connecting);
        if (!pair[0].Transcript.SequenceEqual(pair[1].Transcript) || pair[0].ViewerKey != pair[1].ViewerKey)
            throw new InvalidDataException("Guest transcripts differ");
        byte[] digest = GuestSignal.Digest(target.Directory.ServerId, "ready", pair[0].Transcript);
        byte[] signature = GuestSignal.Sign(viewer, digest);
        digest[0] ^= 1;
        try
        {
            GuestSignal.Verify(pair[0].ViewerKey, digest, signature);
            throw new InvalidOperationException("Guest transcript substitution accepted");
        }
        catch (InvalidDataException) { }
        var nonce = GuestSignal.Nonce();
        var request = new GuestSignal.Start(target.DeviceId, pair[0].ViewerKey,
            GuestSignal.Sign(viewer, GuestSignal.Digest(target.Directory.ServerId, "start", nonce, target.DeviceId, pair[0].ViewerKey)));
        GuestSignal.ValidateStart(target.Directory.ServerId, "start", nonce, request);
        foreach (var attempt in new[] { ("listen", nonce), ("start", GuestSignal.Nonce()) })
        {
            try
            {
                GuestSignal.ValidateStart(target.Directory.ServerId, attempt.Item1, attempt.Item2, request);
                throw new InvalidOperationException("Cross-role or stale guest proof accepted");
            }
            catch (InvalidDataException) { }
        }
        using var first = new ClientWebSocket();
        using var second = new ClientWebSocket();
        using var third = new ClientWebSocket();
        var uri = new UriBuilder(target.Directory.Origin) { Scheme = "wss", Path = GuestSignal.ViewerPath }.Uri;
        foreach (var socket in new[] { first, second, third })
        {
            socket.Options.AddSubProtocol(GuestSignal.Protocol);
            socket.Options.CollectHttpResponseDetails = true;
        }
        await first.ConnectAsync(uri, sockets, deadline.Token);
        await second.ConnectAsync(uri, sockets, deadline.Token);
        try
        {
            await third.ConnectAsync(uri, sockets, deadline.Token);
            throw new InvalidOperationException("Guest per-source quota not enforced");
        }
        catch (WebSocketException) when (third.HttpStatusCode == HttpStatusCode.TooManyRequests) { }
        var firstWire = new GuestSignal.Wire(first);
        _ = await firstWire.Read<string>(deadline.Token);
        await first.SendAsync(new byte[8193].AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
        try
        {
            if ((await first.ReceiveAsync(new byte[1].AsMemory(), deadline.Token)).MessageType != WebSocketMessageType.Close)
                throw new InvalidOperationException("Guest oversized frame accepted");
        }
        catch (WebSocketException) { }
        Console.WriteLine("PASS guest WSS concurrent source limit and oversized message rejection");
        Console.WriteLine("PASS guest WSS identity, signed exchange, address filtering, transcript binding and replay rejection (simulated ICE)");
    }
}
