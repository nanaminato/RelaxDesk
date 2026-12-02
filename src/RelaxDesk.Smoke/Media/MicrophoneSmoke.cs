using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelaxDesk.Core;
using RelaxDesk.Windows;

internal static class MicrophoneSmoke
{
    public static void ListDevices()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Console.WriteLine($"WASAPI capture devices={WindowsAudio.ListMicrophones().Count}"); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new IOException("WASAPI microphone enumeration failed", failure);
    }

    public static async Task Run()
    {
        int sampleCount = MicrophoneProtocol.SamplesPerFrame;
        var signal = new short[sampleCount];
        var decoded = new short[sampleCount];
        for (int i = 0; i < signal.Length; i++) signal[i] = (short)(16000 * Math.Sin(i * Math.PI * 440 / 24000));
        using var encoder = new MicrophoneOpusEncoder();
        using var decoder = new MicrophoneOpusDecoder();

        for (int i = 0; i < 100; i++) decoder.Decode(encoder.Encode(signal), decoded);
        using var process = Process.GetCurrentProcess();
        var initialCpu = process.TotalProcessorTime;
        long payload = 0;
        const int samples = 2000;
        var timings = new double[samples];
        for (int i = 0; i < samples; i++)
        {
            long started = Stopwatch.GetTimestamp();
            byte[] packet = encoder.Encode(signal);
            payload += packet.Length;
            decoder.Decode(packet, decoded);
            timings[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        double cpu = (process.TotalProcessorTime - initialCpu).TotalMilliseconds;
        Array.Sort(timings);
        if (!decoded.Any(sample => sample != 0)) throw new IOException("Opus decoded silence");
        decoder.Decode([], decoded);
        encoder.SetBitrate(16000);
        var smaller = encoder.Encode(signal);
        if (smaller.Length is <= 0 or > MicrophoneProtocol.MaximumPacketBytes)
            throw new IOException("Opus bitrate change produced an invalid frame");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var certificate = SessionCertificate.Create();
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var admission = new MicrophoneAdmission();
        var target = new MicrophoneScope(Guid.NewGuid(), 1, "S-1-5-21-1-2-3-1001", 123);
        var offer = admission.Offer(target, hostApproved: true, viewerStarted: true)!;
        bool sinkSilent = true;
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task Receive()
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token);
            var binding = await Wire.Read(tls, timeout.Token, 2048);
            if (binding != new Packet("microphone-bind-v1", Text: binding.Text) ||
                !admission.TryAttach(offer, target, binding.Text))
                throw new UnauthorizedAccessException("Unbound microphone stream");
            await Wire.Write(tls, new Packet("microphone-bound-v1"), timeout.Token);
            await MicrophoneReceiveWorker.Run(tls, pcm =>
            {
                sinkSilent = !pcm.ContainsAnyExcept((short)0);
                if (!sinkSilent) heard.TrySetResult();
            }, () => admission.CanWrite(offer, target), timeout.Token);
        }

        var receiver = Receive();
        double loopbackMs;
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
            using var tls = new SslStream(socket.GetStream(), false, (_, remote, _, _) =>
                remote?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, timeout.Token);
            await Wire.Write(tls, new Packet("microphone-bind-v1", Text: offer.Ticket), timeout.Token);
            if (await Wire.Read(tls, timeout.Token, 2048) != new Packet("microphone-bound-v1"))
                throw new UnauthorizedAccessException("Microphone binding failed");
            long sentAt = Stopwatch.GetTimestamp();
            for (int i = 0; i < 3; i++)
                await MicrophoneProtocol.Write(tls, new(i + 1, i * 200000, encoder.Encode(signal)), timeout.Token);
            await heard.Task.WaitAsync(timeout.Token);
            loopbackMs = Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds;
            admission.Revoke(offer);
            await tls.ShutdownAsync().WaitAsync(timeout.Token);
        }
        await receiver.WaitAsync(timeout.Token);
        if (!admission.Release(offer)) throw new IOException("Microphone lease was not released");
        if (!sinkSilent) throw new IOException("Microphone sink was not cleared on disconnect");

        string library = Path.Combine(AppContext.BaseDirectory, "opus.dll");
        Console.WriteLine(FormattableString.Invariant(
            $"PASS synthetic microphone Opus + pinned TLS loopback frames={samples} codec_ms_p95={timings[(int)(samples * .95) - 1]:F3} cpu_ms={cpu:F1} payload_kbit_s={payload * 8d / (samples * 20):F1} working_set_mib={process.WorkingSet64 / 1048576d:F1} opus_bytes={new FileInfo(library).Length} tls_first_send_to_fixture_sink_ms={loopbackMs:F1}"));
    }
}
