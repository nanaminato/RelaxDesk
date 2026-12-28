using System.Net;
using System.Net.WebSockets;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RelaxDesk.Core.Connection;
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
    internal static async Task Run(Func<X509Certificate2, (IQuicDatagrams Quic, int Port)>? native = null)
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
        if (native is not null)
        {
            using var reserve = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)reserve.Client.LocalEndPoint!).Port;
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
        if (native is not null) RelayUdpService.Map(app);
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
                int budget = await QuicDatagramAttachment.Accept(quic, ticket, ct);
                for (int i = 0; i < 64; ++i)
                {
                    byte[] bytes = RandomNumberGenerator.GetBytes(budget);
                    await quic.SendAsync(bytes, ct);
                    if (!(await quic.ReceiveAsync(ct)).Span.SequenceEqual(bytes)) throw new IOException("QUIC echo mismatch");
                }
            }
            await socket.SendAsync(new byte[] { 42 }, WebSocketMessageType.Binary, true, context.RequestAborted);
            if (Interlocked.Increment(ref completed) == 2) done.TrySetResult();
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await app.StartAsync(deadline.Token);
        Console.WriteLine(cert.GetCertHashString(HashAlgorithmName.SHA256));
        await done.Task.WaitAsync(deadline.Token);
        await app.StopAsync(deadline.Token);
    }
}
