using System.Net;
using System.Net.WebSockets;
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
    internal static async Task Run()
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
        await using var app = builder.Build();
        app.UseWebSockets();
        int completed = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
            if (context.Request.Path == "/present")
                context.Response.Headers[DeviceRelayProtocol.MediaGrantHeader] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            else if (context.Request.Path != "/stripped") { context.Response.StatusCode = 404; return; }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync(new byte[] { 42 }, WebSocketMessageType.Binary, true, context.RequestAborted);
            if (Interlocked.Increment(ref completed) == 2) done.TrySetResult();
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await app.StartAsync(deadline.Token);
        Console.WriteLine(cert.GetCertHashString(HashAlgorithmName.SHA256));
        await done.Task.WaitAsync(deadline.Token);
        await app.StopAsync(deadline.Token);
    }
}
