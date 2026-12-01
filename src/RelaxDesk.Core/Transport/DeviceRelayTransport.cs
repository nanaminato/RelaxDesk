using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Authentication;

namespace RelaxDesk.Core;

public sealed class DeviceRelayTransport : ISessionTransport, IDisposable
{
    readonly DeviceRelayTarget target;
    readonly HttpClient http;
    readonly HttpMessageInvoker? sockets;
    readonly HttpMessageInvoker? pinnedSockets;
    readonly ECDsa viewerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    long sequence;
    string? session;

    public DeviceRelayTransport(DeviceRelayTarget target) :
        this(target, DeviceDirectoryTls.Handler(target.Directory), null) { }

    internal DeviceRelayTransport(DeviceRelayTarget target, HttpMessageHandler handler, HttpMessageInvoker? sockets)
    {
        this.target = target;
        if (sockets is null && target.Directory.CertificateSha256 is not null)
            pinnedSockets = new HttpMessageInvoker(handler, disposeHandler: false);
        this.sockets = sockets ?? pinnedSockets;
        http = new(handler);
    }

    public async ValueTask<SessionStream> OpenAsync(string host, int port, SessionStreamKind kind, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            if (kind == SessionStreamKind.Control)
            {
                var origin = target.Directory.Origin;
                if (DeviceDirectorySettings.Parse(origin.AbsoluteUri, target.Directory.ServerId.ToString("D")) is null ||
                    !DeviceDirectoryProtocol.IsDeviceId(target.DeviceId) || !DeviceDirectoryProtocol.IsHash(target.HostFingerprint))
                    throw new InvalidDataException("Invalid relay target");
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, DeviceRelayProtocol.SessionPath))
                {
                    Content = JsonContent.Create(new DeviceRelayRequest(target.Directory.ServerId, target.DeviceId, DeviceIdentity.Export(viewerKey)))
                };
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) throw new IOException("Device relay is unavailable");
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(4096, deadline.Token).ConfigureAwait(false);
                session = (await response.Content.ReadFromJsonAsync<DeviceRelaySession>(deadline.Token).ConfigureAwait(false))?.Token;
            }
            if (session is null) throw new IOException("Relay control channel has not been opened");
            var socket = await DeviceRelayProtocol.Open(target.Directory.Origin, DeviceRelayProtocol.ViewerPath,
                session, deadline.Token, kind, sockets, viewerKey, Interlocked.Increment(ref sequence),
                classifyAuthenticationFailure: true).ConfigureAwait(false);
            return new(new RelaySocketStream(socket));
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError ||
            error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { throw new AuthenticationException("Device relay authentication failed", error); }
        catch (Exception error) when (error is HttpRequestException or WebSocketException)
        { throw new IOException("Device relay connection failed", error); }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        { throw new IOException("Device relay connection timed out", error); }
    }

    public void Dispose()
    {
        viewerKey.Dispose();
        pinnedSockets?.Dispose();
        http.Dispose();
    }
}
