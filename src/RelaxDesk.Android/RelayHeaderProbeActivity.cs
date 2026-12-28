#if RELAY_HEADER_TEST
using Android.App;
using Android.OS;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

// Test-only application ID. Only connects to the test fixture through the Android emulator gateway.
[Activity(Name = "com.relaxdesk.test.relayheaders.Probe", Exported = true)]
public sealed class RelayHeaderProbeActivity : Activity
{
    protected override async void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        const string tag = "RelaxDeskHeaders";
        try
        {
            var pin = Intent?.GetStringExtra("pin");
            if (!DeviceDirectoryProtocol.IsHash(pin)) return;
            var origin = new Uri("https://10.0.2.2:49381");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
            var sockets = DeviceDirectoryTls.Handler(false, pin, null);
            var verify = sockets.SslOptions.RemoteCertificateValidationCallback!;
            sockets.SslOptions.RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
            {
                var accepted = verify(sender, cert, chain, errors);
                global::Android.Util.Log.Info(tag, $"tls={errors} accepted={accepted} chain=" +
                    string.Join(",", chain?.ChainStatus.Select(item => item.Status.ToString()) ?? []));
                return accepted;
            };
            using var handler = new HttpMessageInvoker(sockets);
            foreach (var path in new[] { "/present", "/stripped" })
            {
                using var socket = await DeviceRelayProtocol.Open(origin, path,
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), deadline.Token,
                    SessionStreamKind.Control, handler, classifyAuthenticationFailure: true);
                var grant = DeviceRelayProtocol.ReadMediaGrant(socket, origin, handler);
                var data = new byte[4096];
                var reply = await socket.ReceiveAsync(data.AsMemory(), deadline.Token);
                if (reply.Count > 33 && data[0] == 43 && grant is not null && reply.EndOfMessage)
                {
                    using var cert = X509CertificateLoader.LoadCertificate(data.AsSpan(33, reply.Count - 33));
                    if (cert.GetCertHashString(HashAlgorithmName.SHA256) != pin) throw new IOException("Invalid test pin");
                    await using var proxy = await grant.Register(1, 0, deadline.Token);
                    global::Android.Util.Log.Info(tag, "PASS registration");
                    using var quic = MobileQuicDatagrams.ConnectRelay(proxy.Port, cert);
                    int budget = await QuicDatagramAttachment.Connect(quic, Convert.ToHexString(data.AsSpan(1, 32)), deadline.Token);
                    for (int i = 0; i < 64; ++i)
                    {
                        var bytes = await quic.ReceiveAsync(deadline.Token);
                        if (bytes.Length != budget) throw new IOException("QUIC echo size");
                        await quic.SendAsync(bytes, deadline.Token);
                    }
                    reply = await socket.ReceiveAsync(data.AsMemory(), deadline.Token);
                    global::Android.Util.Log.Info(tag, $"PASS mobile QUIC budget={budget} exchanges=64");
                }
                if ((grant is not null) != (path == "/present") || reply.Count != 1 || data[0] != 42)
                    throw new IOException("Upgrade response contract");
            }
            global::Android.Util.Log.Info(tag, "PASS WSS headers and stripped fallback");
            await LibjuiceIceVideoPath.VerifyRuntime();
            global::Android.Util.Log.Info(tag, "PASS patched ICE runtime");
        }
        catch (Exception e)
        {
            for (Exception? error = e; error is not null; error = error.InnerException)
                global::Android.Util.Log.Error(tag, $"FAIL {error.GetType().Name} {error.HResult:X8} " +
                    (error is System.Net.Sockets.SocketException socket ? socket.SocketErrorCode.ToString() :
                     error is HttpRequestException http ? http.HttpRequestError.ToString() :
                     error is System.Net.WebSockets.WebSocketException web ? web.WebSocketErrorCode.ToString() : ""));
        }
        finally { Finish(); }
    }
}
#endif
