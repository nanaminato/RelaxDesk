using System.Net;
using System.Net.WebSockets;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Rendezvous;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RelaxDesk.Core.Rendezvous;

namespace RelaxDesk.Tests.Rendezvous;

internal static class RelayHeaderFixture
{
    internal static async Task Run(Func<X509Certificate2, (IQuicDatagrams Quic, int Port)>? native = null,
        Func<X509Certificate2, (IQuicDatagrams Quic, int Port)>? direct = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.Parse("10.0.2.2"));
        request.CertificateExtensions.Add(san.Build());
        using var temporary = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // Schannel's server credentials require a key accessible through its key provider.
        var pfx = temporary.Export(X509ContentType.Pfx);
        using var cert = X509CertificateLoader.LoadPkcs12(pfx, (string?)null);
        CryptographicOperations.ZeroMemory(pfx);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 49381, listen => listen.UseHttps(cert)));
        RelayBroker.MediaControl? owner = null;
        int relayPort = 0;
        if (native is not null)
        {
            using var reserve = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)reserve.Client.LocalEndPoint!).Port;
            relayPort = port;
            var limits = RelayLimits.Read(new ConfigurationBuilder().Build()) with
            {
                Udp = new RelayUdpOptions([IPAddress.Loopback], port, port, 12000, 32L << 20, 48000, 256L << 20, 320000)
            };
            var broker = new RelayBroker(TimeProvider.System, limits);
            using var viewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            owner = RelayUdpChecks.Open(broker, viewer, 0).Group.Media!;
            builder.Services.AddSingleton(limits);
            builder.Services.AddSingleton(broker);
            builder.Services.AddHostedService<RelayUdpService>();
        }
        await using var app = builder.Build();
        if (native is not null)
        {
            RelayUdpService.Map(app);
            app.MapGet("/usb", async (HttpContext context) =>
            {
                if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
                using var link = await context.WebSockets.AcceptWebSocketAsync();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                stop.CancelAfter(TimeSpan.FromSeconds(25));
                var port = new byte[2];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(port, checked((ushort)relayPort));
                await link.SendAsync(port, WebSocketMessageType.Binary, true, stop.Token);
                try { await UsbDatagramHop.Run(link, relayPort, false, stop.Token); }
                catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
            });
        }
        if (direct is not null)
        {
            int attempted = 0;
            app.MapGet("/ipv6", async (HttpContext context) =>
            {
                if (!context.WebSockets.IsWebSocketRequest || Interlocked.Increment(ref attempted) > 30)
                { context.Response.StatusCode = 400; return; }
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                using var stream = new RelaySocketStream(socket);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var ct = deadline.Token;
                var (quic, port) = direct(cert);
                using var endpoint = quic;
                using var ice = new LibjuiceIceVideoPath(AddressFamilyPreference.IPv6Only,
                    new IPEndPoint(IPAddress.Loopback, port), null, 3478);
                var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(20));
                byte[] data = [.. Convert.FromHexString(ticket.Value), .. cert.RawData];
                byte[] header = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
                await stream.WriteAsync(header, ct);
                await stream.WriteAsync(data, ct);
                await TabletMediaProbe.Nominate(stream, ice, Console.Error.WriteLine, ct);
                using var bind = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bind.CancelAfter(QuicDatagramAttachment.ProbeLimit + TimeSpan.FromSeconds(1));
                int budget = await QuicDatagramAttachment.Accept(quic, ticket, bind.Token);
                await TabletMediaProbe.Exchange(quic, budget, true, ct);
                Console.Error.WriteLine($"PASS Windows direct IPv6 confirmed frames={TabletMediaProbe.Frames} budget={budget}");
                await stream.WriteAsync(new byte[] { 42 }, ct);
            });
        }
        app.UseWebSockets();
        int completed = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/present", Serve);
        app.MapGet("/stripped", Serve);
        async Task Serve(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
            if (context.Request.Path == "/present")
                context.Response.Headers[DeviceRelayProtocol.MediaGrantHeader] = owner?.Viewer.Grant ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            else if (context.Request.Path != "/stripped") { context.Response.StatusCode = 404; return; }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var control = new RelaySocketStream(socket);
            if (native is not null && context.Request.Path == "/present")
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                var ct = timeout.Token;
                var (quic, port) = native(cert);
                using var endpoint = quic;
                var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(20));
                byte[] hello = [43, .. Convert.FromHexString(ticket.Value), .. cert.RawData];
                await socket.SendAsync(hello, WebSocketMessageType.Binary, true, ct);
                using var http = new HttpMessageInvoker(DeviceDirectoryTls.Handler(false, cert.GetCertHashString(HashAlgorithmName.SHA256), null));
                var grant = new RelayMediaGrant(new Uri("https://127.0.0.1:49381"), owner!.Host.Grant, http);
                await using var proxy = await grant.Register(1, port, ct);
                using var attach = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attach.CancelAfter(QuicDatagramAttachment.ProbeLimit + TimeSpan.FromSeconds(1));
                var probe = new QuicDatagramAttachment.RelayProbe(1);
                int budget = await QuicDatagramAttachment.Accept(quic, ticket, attach.Token, probe);
                using var resultDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                resultDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                var result = Wire.Read(control, resultDeadline.Token, 2048);
                await probe.RepeatConfirmation(result, attach.Token);
                if (QuicRecoveryProtocol.ReadResult(await result, 1, budget, false) != budget)
                    throw new IOException("Mobile attachment result mismatch");
                for (int i = 0; i < 64; ++i)
                {
                    byte[] bytes = RandomNumberGenerator.GetBytes(budget);
                    await quic.SendAsync(bytes, ct);
                    if (!(await quic.ReceiveAsync(ct)).Span.SequenceEqual(bytes)) throw new IOException("QUIC echo mismatch");
                }
                await TabletMediaProbe.Exchange(quic, budget, true, ct);
            }
            await socket.SendAsync(new byte[] { 42 }, WebSocketMessageType.Binary, true, context.RequestAborted);
            if (Interlocked.Increment(ref completed) == 2) done.TrySetResult();
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(direct is null ? 45 : 150));
        await app.StartAsync(deadline.Token);
        Console.WriteLine(cert.GetCertHashString(HashAlgorithmName.SHA256));
        await done.Task.WaitAsync(deadline.Token);
        await app.StopAsync(deadline.Token);
    }
}
