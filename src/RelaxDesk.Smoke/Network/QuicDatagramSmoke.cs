using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Smoke.Network;

internal static class QuicDatagramSmoke
{
    public static async Task Run(string native, bool pkcs12 = false, bool impairment = false, bool queueComparison = false,
        bool mixedMedia = false, bool largeFrames = false)
    {
        string library = Path.GetFullPath(native);
        NativeLibrary.SetDllImportResolver(typeof(WindowsQuicDatagrams).Assembly,
            (name, _, _) => name == "RelaxDesk.Native.dll" ? NativeLibrary.Load(library) : 0);
        byte[]? pfx = null, password = null;
        using var certificate = pkcs12
            ? SessionCertificate.CreateWithPkcs12(out pfx, out password)
            : SessionCertificate.Create();
        try
        {
            if (largeFrames)
            {
                foreach (bool repair in new[] { false, true })
                    await MeasureDelivery(certificate, 65536, NetLabHop.Enabled ? 0 : 100, false, repair: repair, lab: NetLabHop.Enabled);
            }
            else if (mixedMedia)
            {
                foreach (int limit in new[] { 248, 32, 32, 248 })
                    await MeasureDelivery(certificate, 64 * 1024, dropEvery: 100, shaped: false, sendLimit: limit, mixedMedia: true);
            }
            else if (queueComparison)
            {
                foreach (int limit in new[] { 248, 32, 96, 96, 32, 248 })
                    await MeasureDelivery(certificate, 64 * 1024, dropEvery: 100, shaped: false, sendLimit: limit);
                foreach (int limit in new[] { 248, 32 })
                    await MeasureDelivery(certificate, 64 * 1024, dropEvery: 0, shaped: false, sendLimit: limit);
                foreach (int limit in new[] { 32, 248 })
                    await MeasureDelivery(certificate, 8 * 1024, dropEvery: 0, shaped: true, sendLimit: limit);
            }
            else if (impairment)
            {
                await MeasureDelivery(certificate, 8 * 1024, dropEvery: 0, shaped: false);
                await MeasureDelivery(certificate, 8 * 1024, dropEvery: 100, shaped: false);
                await MeasureDelivery(certificate, 64 * 1024, dropEvery: 0, shaped: false);
                await MeasureDelivery(certificate, 64 * 1024, dropEvery: 100, shaped: false);
                await MeasureDelivery(certificate, 8 * 1024, dropEvery: 0, shaped: true);
            }
            else await VerifyDatagrams(certificate, pfx, password);
        }
        finally
        {
            if (pfx is not null) CryptographicOperations.ZeroMemory(pfx);
            if (password is not null) CryptographicOperations.ZeroMemory(password);
        }
    }

    private static async Task MeasureDelivery(X509Certificate2 certificate, int bytes, int dropEvery, bool shaped,
        int? sendLimit = null, bool mixedMedia = false, bool repair = false, bool lab = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var host = WindowsQuicDatagrams.Listen(IPAddress.Loopback, certificate);
        if (sendLimit is int limit) host.SetVideoSendLimit(limit);
        await using var relay = lab ? null : new UdpLossRelay(new(IPAddress.Loopback, host.Port));
        using var hop = lab ? new NetLabHop.Udp(new(IPAddress.Loopback, host.Port)) : null;
        using var viewer = WindowsQuicDatagrams.Connect(hop?.Endpoint ?? relay!.Endpoint, certificate);
        int budget = Math.Min(await host.WaitForBudget(deadline.Token), await viewer.WaitForBudget(deadline.Token));
        var writer = new DatagramVideoChannel(budget, host.SendAsync, host.ReceiveAsync) { KeyFrameRepair = repair };
        const string ticket = "loopback audio";
        var audioWriter = mixedMedia ? new OpusAudioDatagrams(host, budget, ticket) : null;
        var audioReader = mixedMedia ? new OpusAudioDatagrams(viewer, budget, ticket) : null;
        var reader = new DatagramVideoChannel(budget, viewer.SendAsync,
            audioReader is null ? viewer.ReceiveAsync : audioReader.ReceiveVideo) { KeyFrameRepair = repair };
        if (dropEvery > 0) relay!.EnableLoss(dropEvery);
        if (shaped) relay!.EnableShaping();
        const int offered = 50;
        var payload = new byte[bytes];
        new Random(44).NextBytes(payload);
        var smallPayload = mixedMedia ? payload[..(8 * 1024)] : payload;
        var sent = new long[offered];
        var samples = new List<double>(offered);
        var submits = new List<double>(offered);
        var burstSamples = new List<double>(offered / 5);
        var audioPayload = new byte[320];
        new Random(45).NextBytes(audioPayload);
        const int audioOffered = offered * 5;
        var audioSent = new long[audioOffered];
        var audioSamples = new List<double>(audioOffered);
        int audioSendTimeouts = 0;
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var receive = Receive();
        long origin = System.Diagnostics.Stopwatch.GetTimestamp();
        var audioReceive = audioReader is null ? Task.CompletedTask : ReceiveAudio(audioReader);
        var audioSend = audioWriter is null ? Task.CompletedTask : SendAudio(audioWriter);
        for (int i = 0; i < offered; i++)
        {
            Volatile.Write(ref sent[i], System.Diagnostics.Stopwatch.GetTimestamp());
            await writer.Write(new(MediaCodec.H264, i + 1, i * 1_000_000L, 1280, 720, true, false, 0, 0, [], FramePayload(i)),
                deadline.Token);
            submits.Add(System.Diagnostics.Stopwatch.GetElapsedTime(sent[i]).TotalMilliseconds);
            var remaining = TimeSpan.FromMilliseconds((i + 1) * 100) - System.Diagnostics.Stopwatch.GetElapsedTime(origin);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, deadline.Token);
        }
        await audioSend;
        await Task.Delay(300, deadline.Token);
        await reading.CancelAsync();
        await Task.WhenAll(receive, audioReceive);
        if (lab && samples.Count == 0 || !lab && dropEvery == 0 && !shaped && samples.Count != offered ||
            dropEvery > 0 && relay!.Dropped == 0 || shaped && (relay!.Shaped == 0 || relay.ReorderedPairs == 0) ||
            mixedMedia && audioSamples.Count == 0)
            throw new IOException("QUIC delivery probe did not exercise its configured path");
        Console.WriteLine(FormattableString.Invariant(
            $"QUIC delivery max_payload_bytes={bytes} packet_budget={budget} send_limit={sendLimit ?? 248} drop_every={dropEvery} shaped={shaped} complete={samples.Count}/{offered} udp_dropped={relay?.Dropped ?? 0} reordered_pairs={relay?.ReorderedPairs ?? 0} frame_p95_ms={P95(samples)} repair={repair} submit_p95_ms={P95(submits)} rx_drops={viewer.ReadPathStatistics()?.ReceiverQueueDrops} cc={host.ReadCongestionSettings()?.Algorithm} repaired={reader.RepairedFragments} retired={reader.ReadStatistics().DiscardedAssemblies}"));
        if (audioReader is not null)
        {
            Console.WriteLine(FormattableString.Invariant(
                $"QUIC mixed media burst_complete={burstSamples.Count}/{offered / 5} burst_p95_ms={P95(burstSamples)} audio_played={audioSamples.Count}/{audioOffered} audio_playout_p95_ms={P95(audioSamples)} audio_send_timeouts={audioSendTimeouts}"));
        }

        byte[] FramePayload(int index) => index % 5 == 0 ? payload : smallPayload;

        async Task SendAudio(OpusAudioDatagrams audio)
        {
            for (int i = 0; i < audioOffered; i++)
            {
                var remaining = TimeSpan.FromMilliseconds(i * 20) - System.Diagnostics.Stopwatch.GetElapsedTime(origin);
                if (remaining > TimeSpan.Zero) await Task.Delay(remaining, deadline.Token);
                using var submission = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                submission.CancelAfter(60);
                Volatile.Write(ref audioSent[i], System.Diagnostics.Stopwatch.GetTimestamp());
                try { await audio.Send(audioPayload, i + 1, i * 200_000L, i == 0, submission.Token); }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { audioSendTimeouts++; }
            }
        }

        async Task ReceiveAudio(OpusAudioDatagrams audio)
        {
            try
            {
                while (true)
                {
                    var packet = await audio.Read(reading.Token);
                    if (packet.Payload.Length == 0) continue;
                    if (packet.Sequence < 1 || packet.Sequence > audioOffered || !packet.Payload.AsSpan().SequenceEqual(audioPayload))
                        throw new IOException("A QUIC audio packet did not match the original payload");
                    audioSamples.Add(System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref audioSent[packet.Sequence - 1])).TotalMilliseconds);
                }
            }
            catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        }

        async Task Receive()
        {
            try
            {
                while (true)
                {
                    var frame = await reader.Read(reading.Token);
                    if (frame.Sequence < 1 || frame.Sequence > offered ||
                        !frame.Data.AsSpan().SequenceEqual(FramePayload((int)frame.Sequence - 1)))
                        throw new IOException("An impaired QUIC frame did not match the original payload");
                    long sentAt = Volatile.Read(ref sent[frame.Sequence - 1]);
                    double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds;
                    samples.Add(elapsed);
                    if (mixedMedia && (frame.Sequence - 1) % 5 == 0) burstSamples.Add(elapsed);
                }
            }
            catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
        }
    }

    private static string P95(List<double> samples)
    {
        samples.Sort();
        return samples.Count == 0 ? "unavailable" :
            samples[(int)Math.Ceiling(samples.Count * .95) - 1].ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task VerifyDatagrams(X509Certificate2 certificate, byte[]? pfx, byte[]? password)
    {
        WindowsQuicDatagrams OpenListener() => pfx is null
            ? WindowsQuicDatagrams.Listen(IPAddress.Loopback, certificate)
            : WindowsQuicDatagrams.ListenWithPkcs12(IPAddress.Loopback, certificate, pfx, password!);

        using var wrong = SessionCertificate.Create();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using (var host = OpenListener())
        using (var viewer = WindowsQuicDatagrams.Connect(new(IPAddress.Loopback, host.Port), certificate))
        {
            int budget = Math.Min(await host.WaitForBudget(deadline.Token), await viewer.WaitForBudget(deadline.Token));
            if (host.SetSendDscp(34) != 34)
                throw new IOException("MsQuic did not retain the requested send DSCP");
            Console.WriteLine("PASS MsQuic accepted and reported send DSCP 34");
            foreach (var (name, endpoint) in new[] { ("Host", host), ("Viewer", viewer) })
            {
                var settings = endpoint.ReadCongestionSettings();
                if (settings is not { InitialWindowPackets: > 0 } effective)
                    throw new IOException($"Could not read effective MsQuic congestion settings for {name}");
                Console.WriteLine($"PASS MsQuic congestion settings {name}: algorithm={effective.Algorithm} initial_window_packets={effective.InitialWindowPackets} pacing={effective.Pacing}");
            }
            var tx = new DatagramVideoChannel(budget, host.SendAsync, host.ReceiveAsync);
            var rx = new DatagramVideoChannel(budget, viewer.SendAsync, viewer.ReceiveAsync);
            var pixels = Enumerable.Range(0, 8200).Select(i => (byte)i).ToArray();
            var frame = new MediaFrame(MediaCodec.H264, 1, 50, 640, 360, true, true, 0, 0, [1, 2], pixels);
            var receive = rx.Read(deadline.Token);
            await tx.Write(frame, deadline.Token);
            var received = await receive;
            if (received.Sequence != 1 || !received.Data.SequenceEqual(pixels) || !received.Metadata.SequenceEqual(frame.Metadata))
                throw new IOException("QUIC video frame reassembly mismatch");
            byte[] response = [0x52, 0x44, 0x51, 0x02];
            await viewer.SendAsync(response, deadline.Token);
            if (!(await host.ReceiveAsync(deadline.Token)).Span.SequenceEqual(response))
                throw new IOException("QUIC reverse datagram mismatch");
            Console.WriteLine($"PASS encrypted MsQuic DATAGRAM video frame and reverse datagram; bytes={received.Data.Length} datagram_budget={budget}");
        }

        using var otherHost = OpenListener();
        using var wrongViewer = WindowsQuicDatagrams.Connect(new(IPAddress.Loopback, otherHost.Port), wrong);
        try { await wrongViewer.WaitForBudget(deadline.Token); }
        catch (IOException error) when (error.Data["QuicStatus"] is int status && status == unchecked((int)0x8041012A))
        {
            Console.WriteLine("PASS MsQuic DATAGRAM endpoint rejected wrong certificate");
            return;
        }
        throw new IOException("QUIC DATAGRAM authenticated the wrong host certificate");
    }

}