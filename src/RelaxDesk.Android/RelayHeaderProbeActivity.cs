#if RELAY_HEADER_TEST
using Android.App;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Tests.Rendezvous;
using Android.OS;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Rendezvous;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Mobile;

// Isolated probe package. The fixture is reached via the emulator gateway or a loopback-only ADB reverse.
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
            bool usb = Intent?.GetBooleanExtra("usb", false) == true;
            var origin = new Uri(usb ? "https://127.0.0.1:49381" : "https://10.0.2.2:49381");
            bool direct = usb && Intent?.GetBooleanExtra("ipv6", false) == true;
            int rounds = direct ? Math.Clamp(Intent?.GetIntExtra("rounds", 1) ?? 1, 1, 30) : 1;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(32 + 3 * rounds));
            if (usb)
            {
                await Task.Run(() => CheckIce(deadline.Token));
                global::Android.Util.Log.Info(tag, "PASS four native ICE preferences and bidirectional data");
            }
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
            if (direct)
            {
                for (int i = 1; i <= rounds; ++i)
                {
                    using var sample = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    sample.CancelAfter(TimeSpan.FromSeconds(10));
                    try { await Task.Run(() => DirectVideo(origin, pin!, handler, i, sample.Token)); }
                    catch (Exception error) when (!deadline.IsCancellationRequested &&
                        error is IOException or WebSocketException or System.OperationCanceledException or SocketException)
                    {
                        global::Android.Util.Log.Warn(tag, $"direct_sample n={i} result=failed reason={error.GetType().Name}");
                    }
                }
            }
            using var hop = usb ? await DeviceRelayProtocol.Open(origin, "/usb",
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), deadline.Token, invoker: handler) : null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            Task? bridge = null;
            if (hop is not null)
            {
                var header = new byte[2];
                var response = await hop.ReceiveAsync(header.AsMemory(), deadline.Token);
                if (response.Count != 2 || !response.EndOfMessage) throw new IOException("USB fixture unavailable");
                int port = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(header);
                bridge = Task.Run(() => UsbDatagramHop.Run(hop, port, true, stop.Token));
            }
            try
            {
                bool loss = Intent?.GetBooleanExtra("loss", false) == true;
                await Task.Run(() => CheckRelay(origin, pin!, handler, deadline, loss));
            }
            finally
            {
                stop.Cancel();
                if (bridge is not null)
                {
                    try { await bridge; }
                    catch (System.OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }
            global::Android.Util.Log.Info(tag, "PASS WSS headers and stripped fallback");
            await LibjuiceIceVideoPath.VerifyRuntime();
            global::Android.Util.Log.Info(tag, "PASS patched ICE runtime");
        }
        catch (Exception e)
        {
            for (Exception? error = e; error is not null; error = error.InnerException)
                global::Android.Util.Log.Error(tag, $"FAIL {error.GetType().Name} {error.HResult:X8} " +
                    (error is SocketException socket ? socket.SocketErrorCode.ToString() :
                     error is HttpRequestException http ? http.HttpRequestError.ToString() :
                     error is WebSocketException web ? web.WebSocketErrorCode.ToString() : ""));
        }
        finally { Finish(); }
    }

    private static async Task CheckIce(CancellationToken ct)
    {
        foreach (var preference in Enum.GetValues<AddressFamilyPreference>())
        {
            var family = preference.PreferredFamily();
            var bind = family == AddressFamily.InterNetworkV6 ? "::1" : "127.0.0.1";
            using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var a = new LibjuiceIceVideoPath(preference, (IPEndPoint)sender.Client.LocalEndPoint!, null, 3478, bind);
            using var b = new LibjuiceIceVideoPath(preference, (IPEndPoint)receiver.Client.LocalEndPoint!, null, 3478, bind);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            var token = limit.Token;
            var descriptions = await Task.WhenAll(a.Gather(token), b.Gather(token));
            string Offer(int i) => IceVideoProtocol.FilterLoopbackProbe(descriptions[i]) ??
                throw new IOException("Missing native loopback candidate");
            var result = await Task.WhenAll(a.Nominate(Offer(1), token), b.Nominate(Offer(0), token));
            if (!result.All(ok => ok) || a.SelectedRemote?.Family != family || b.SelectedRemote?.Family != family)
                throw new IOException("Wrong ICE family");
            var bytes = RandomNumberGenerator.GetBytes(128);
            await sender.SendAsync(bytes, a.LocalProxy, token);
            if (!(await receiver.ReceiveAsync(token)).Buffer.SequenceEqual(bytes)) throw new IOException("ICE forward");
            await receiver.SendAsync(bytes, b.LocalProxy, token);
            if (!(await sender.ReceiveAsync(token)).Buffer.SequenceEqual(bytes)) throw new IOException("ICE reverse");
            global::Android.Util.Log.Info("RelaxDeskHeaders", $"PASS ice={preference} family={family}");
        }
    }

    private static async Task DirectVideo(Uri origin, string pin, HttpMessageInvoker handler, int round, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        const string tag = "RelaxDeskHeaders";
        using var socket = await DeviceRelayProtocol.Open(origin, "/ipv6",
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), ct, invoker: handler);
        using var stream = new RelaySocketStream(socket);
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 64 or > 4096) throw new IOException("Invalid test certificate size");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, ct);
        using var cert = X509CertificateLoader.LoadCertificate(payload.AsSpan(32));
        if (cert.GetCertHashString(HashAlgorithmName.SHA256) != pin) throw new IOException("Invalid test pin");
        using var ice = new LibjuiceIceVideoPath(AddressFamilyPreference.IPv6Only, null, null, 3478);
        await TabletMediaProbe.Nominate(stream, ice, line => global::Android.Util.Log.Info(tag, line), ct);
        using var quic = MobileQuicDatagrams.Connect(ice.LocalProxy, cert);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(QuicDatagramAttachment.ProbeLimit);
        int budget = await QuicDatagramAttachment.Connect(quic, Convert.ToHexString(payload.AsSpan(0, 32)), probe.Token);
        global::Android.Util.Log.Info(tag, $"PASS direct IPv6 QUIC attachment budget={budget}");
        long first = 0;
        await TabletMediaProbe.Exchange(quic, budget, false, ct, () => first = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        await stream.ReadExactlyAsync(header.AsMemory(0, 1), ct);
        if (header[0] != 42) throw new IOException("Missing host validation");
        global::Android.Util.Log.Info(tag, $"direct_sample n={round} result=ok first_ms={first} frames={TabletMediaProbe.Frames}");
    }

    private static async Task CheckRelay(Uri origin, string pin, HttpMessageInvoker handler, CancellationTokenSource deadline, bool loss)
    {
        const string tag = "RelaxDeskHeaders";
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
                global::Android.Util.Log.Info(tag, "PASS native QUIC open");
                using var attach = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                attach.CancelAfter(QuicDatagramAttachment.ProbeLimit);
                var probe = new QuicDatagramAttachment.RelayProbe(1);
                var fault = loss ? new RelayAttachmentLoss(quic, 1, 1) : null;
                IQuicDatagrams channel = fault is null ? quic : fault;
                int budget = await QuicDatagramAttachment.Connect(channel, Convert.ToHexString(data.AsSpan(1, 32)), attach.Token, probe);
                probe.Enter("media");
                fault?.Verify(probe.Report("staged"));
                using var control = new RelaySocketStream(socket);
                await Wire.Write(control, QuicRecoveryProtocol.Result(1, budget), deadline.Token);
                global::Android.Util.Log.Info(tag, $"PASS media attachment budget={budget} retries={probe.Retries}");
                for (int i = 0; i < 64; ++i)
                {
                    var bytes = await quic.ReceiveAsync(deadline.Token);
                    if (bytes.Length != budget) throw new IOException("QUIC echo size");
                    await quic.SendAsync(bytes, deadline.Token);
                    if (i % 16 == 0) global::Android.Util.Log.Info(tag, $"echo count={i + 1}");
                }
                await TabletMediaProbe.Exchange(quic, budget, false, deadline.Token);
                global::Android.Util.Log.Info(tag, $"PASS Relay decoded={TabletMediaProbe.Frames}");
                reply = await socket.ReceiveAsync(data.AsMemory(), deadline.Token);
                global::Android.Util.Log.Info(tag, $"PASS mobile QUIC budget={budget} exchanges=64");
            }
            if ((grant is not null) != (path == "/present") || reply.Count != 1 || data[0] != 42)
                throw new IOException("Upgrade response contract");
        }
    }
}
#endif
