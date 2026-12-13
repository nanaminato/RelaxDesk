using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Smoke.Support;
using RelaxDesk.Windows.Transport;

namespace RelaxDesk.Smoke.Media;

internal static class AudioRecoverySmoke
{
    public static async Task Run(string hostPath, bool opus = false, bool datagrams = false, bool quicStream = false, bool udpUnavailable = false, bool verifyUpgrade = false, bool recoverVideoCarrier = false, bool hostDrop = false)
    {
        var fixture = Directory.CreateTempSubdirectory("relaxdesk-audio-");
        string marker = Path.Combine(fixture.FullName, "cut-audio");
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        const string user = "audio-smoke";
        string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var start = ChildProcess.Create(hostPath, "--shell", "--file-root", fixture.FullName, "127.0.0.1",
            port.ToString(), "test-audio");
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, secret));
        start.Environment["RELAXDESK_TEST_AUDIO_CUT_FILE"] = hostDrop ? Path.Combine(fixture.FullName, "unused-tcp-cut") : marker;
        if (hostDrop) start.Environment["RELAXDESK_ACCEPTANCE_AUDIO_DROP_FILE"] = marker;
        using var host = Process.Start(start) ?? throw new IOException("Host launch failed");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(verifyUpgrade || recoverVideoCarrier ? 100 : 30));
        var ct = deadline.Token;
        AudioDatagramCut? cut = null;
        int probes = 0;
        using var viewer = new SessionClient
        {
            Network = datagrams || quicStream || udpUnavailable || recoverVideoCarrier ? NetworkMode.Auto : NetworkMode.Tcp,
            ConnectQuic = recoverVideoCarrier ? (endpoint, certificate) =>
                {
                    if (++probes == 1) throw new IOException("Injected initial UDP failure");
                    return WindowsQuicDatagrams.Connect(endpoint, certificate);
                } : datagrams ? (endpoint, certificate) => cut = new(WindowsQuicDatagrams.Connect(endpoint, certificate))
                : quicStream ? WindowsQuicDatagrams.Connect
                : udpUnavailable ? (_, _) => throw new IOException("Injected UDP failure") : null,
            RequestQuicAttachments = quicStream,
            RequestQuicFile = quicStream,
            RequestAudioDatagrams = datagrams || recoverVideoCarrier,
            RequestQuicRecovery = recoverVideoCarrier,
            RequestAudioRecovery = true,
            SupportsSystemOpus = opus,
            RequestFileResume = false,
            OpenDeviceKey = () => ECDsa.Create(ECCurve.NamedCurves.nistP256)
        };
        Task<string>? fixtureOutput = null;
        try
        {
            var listening = await ReadEvent("listening");
            string pin = listening.GetProperty("serverFingerprint").GetString() ?? throw new IOException("Missing Host pin");
            var connecting = viewer.ConnectWithPassword("127.0.0.1", port, pin, user, secret,
                (_, _) => Task.FromResult(false), ct);
            var request = await ReadEvent("approval-request");
            if (string.IsNullOrEmpty(request.GetProperty("deviceFingerprint").GetString()))
                throw new IOException("Host did not verify the fixture device");
            await host.StandardInput.WriteLineAsync("APPROVE " + request.GetProperty("sessionId").GetString());
            await host.StandardInput.FlushAsync(ct);
            fixtureOutput = host.StandardOutput.ReadToEndAsync();
            await connecting;
            if (!viewer.SupportsAudioRecovery || viewer.AudioData is not { } initialAudio)
                throw new IOException("Host did not approve a recoverable audio stream");

            if (viewer.SystemAudioOpusBitrate != (opus ? 128_000 : 0))
                throw new IOException("Unexpected negotiated audio codec");

            if (quicStream && !viewer.AudioUsesQuic || udpUnavailable &&
                (viewer.Video.TransportName != "TCP/TLS" || viewer.AudioUsesQuic || viewer.AudioUsesDatagrams))
                throw new IOException("Unexpected selected audio or video carrier");
            var video = viewer.Video;
            var control = viewer.Control;
            if (viewer.DisplayState is { } display)
                await Wire.Write(control, new("display-ready-v2", 1, DisplayGeneration: display.Generation), ct);
            var firstVideo = await video.Read(ct);
            if (quicStream)
            {
                if (!viewer.FileUsesQuic || !viewer.ClipboardUsesQuic || viewer.Data is null || viewer.ClipboardData is null)
                    throw new IOException("Expected QUIC file and clipboard streams alongside Opus");
                await using var files = new RelaxDesk.Core.Transfers.FileTransferClient(viewer.Data, ct);
                string path = Path.Combine(fixture.FullName, "attachment.txt");
                byte[] payload = new byte[8 * 1024 * 1024 + 77];
                new Random(879).NextBytes(payload);
                string copy = Path.Combine(fixture.FullName, "copy.bin");
                try
                {
                    var elapsed = Stopwatch.StartNew();
                    await files.Upload("attachment.txt", new MemoryStream(payload), false, ct);
                    double upload = elapsed.Elapsed.TotalSeconds;
                    if (!File.ReadAllBytes(path).SequenceEqual(payload)) throw new IOException("File content mismatch");
                    var destination = new RelaxDesk.Windows.Transfers.WindowsFileRoot(fixture.FullName);
                    elapsed.Restart();
                    await files.Download("attachment.txt", size => destination.CreateUpload("copy.bin", size, false), ct);
                    double download = elapsed.Elapsed.TotalSeconds;
                    if (!File.ReadAllBytes(copy).SequenceEqual(payload)) throw new IOException("Download content mismatch");
                    Console.WriteLine($"PASS QUIC file round trip and clipboard stream binding with Opus, upload_MiB_s={8/upload:F2} download_MiB_s={8/download:F2}");
                }
                finally { File.Delete(path); File.Delete(copy); }
            }
            long videoSequence = firstVideo.Sequence;
            long maximumVideoGapTicks = 0;
            using var stopVideo = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task videoReader = Task.CompletedTask;
            long cutAt = 0;
            if (recoverVideoCarrier)
            {
                videoReader = ReadVideoContinuously();
                await VerifyRecoveredCarrier(initialAudio);
                await stopVideo.CancelAsync();
                try { await videoReader; }
                catch (OperationCanceledException) when (stopVideo.IsCancellationRequested) { }
                return;
            }
            if (datagrams)
            {
                if (!viewer.AudioUsesDatagrams || viewer.AudioDatagrams is not { } path || cut is null)
                    throw new IOException("No authenticated audio datagram path");
                videoReader = ReadVideoContinuously();
                using var decoder = new SystemAudioOpusReceiver();
                var initial = await decoder.Read(initialAudio, ct, path);
                if (initial.Bytes == 0 || initial.Frame.Frames != SystemAudioFormat.FrameSamples)
                    throw new IOException("Audio datagram decode failed");

                cutAt = Stopwatch.GetTimestamp();
                SetDatagramLoss(true);
                try
                {
                    while (true) await decoder.Read(initialAudio, ct, path);
                }
                catch (IOException) when (!ct.IsCancellationRequested)
                {
                    initialAudio.Dispose();
                }
            }
            else
            {
                _ = await ReadFirstPacket(initialAudio);
                cutAt = Stopwatch.GetTimestamp();
                if (quicStream) initialAudio.Dispose();
                else await File.WriteAllTextAsync(marker, "", ct);
            }
            Packet offer;
            do { offer = await SessionControl.Read(control, ct); }
            while (offer.Kind != AudioRecoveryProtocol.OfferKind);
            using var replacement = await viewer.ReattachAudio(offer, ct) ?? throw new IOException("Missing reliable audio attachment");
            using var replacementDecoder = verifyUpgrade ? new SystemAudioOpusReceiver() : null;
            bool recovered = replacementDecoder is null ? await ReadFirstPacket(replacement) :
                (await replacementDecoder.Read(replacement, ct)).Frame.Discontinuity;
            double recoveredMs = Stopwatch.GetElapsedTime(cutAt).TotalMilliseconds;
            if (offer.Sequence != 1 || !recovered)
                throw new IOException("Recovered audio stream did not deliver a fresh discontinuity");

            try
            {
                using var duplicate = await viewer.ReattachAudio(offer, ct);
                throw new IOException("Audio recovery offer was accepted twice");
            }
            catch (AuthenticationException) { }

            await Wire.Write(control, new("ping-v2", 2, QueryVideoQueue: true), ct);
            Packet reply;
            do { reply = await SessionControl.Read(control, ct); }
            while (reply.Kind != "pong-v2" || reply.Sequence != 2);
            viewer.ObserveControlPong(reply);
            if (opus && viewer.HostAudioQueue is not { IsValid: true })
                throw new IOException("Host audio send queue statistics missing");
            if (verifyUpgrade) await VerifyUpgrade(replacement, replacementDecoder!);
            if (datagrams)
            {
                if (viewer.AudioUsesDatagrams != verifyUpgrade || viewer.Video.TransportName != "UDP" || Interlocked.Read(ref videoSequence) <= firstVideo.Sequence)
                    throw new IOException("Audio cut changed or stalled the video path");
                await stopVideo.CancelAsync();
                try { await videoReader; }
                catch (OperationCanceledException) when (stopVideo.IsCancellationRequested) { }
            }
            else if ((await video.Read(ct)).Sequence <= firstVideo.Sequence)
                throw new IOException("Original video stream did not advance");
            string carrier = datagrams ? "QUIC Datagram Opus" : quicStream ? "QUIC Stream Opus" :
                udpUnavailable ? "Opus TCP/TLS after UDP unavailable" : opus ? "Opus TCP/TLS" : "PCM TCP/TLS";
            Console.WriteLine($"PASS {carrier} audio reattached in {recoveredMs:F1} ms with original video and control intact");

            async Task VerifyRecoveredCarrier(Stream reliable)
            {
                if (!viewer.SupportsQuicRecovery || viewer.AudioUsesDatagrams || video.TransportName != "TCP/TLS")
                    throw new IOException("Initial UDP failure did not leave a reliable session");
                using var audioStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                long packets = 0;
                Task readAudio = ReadReliable();
                try
                {
                    Packet message;
                    do { message = await SessionControl.Read(control, ct); }
                    while (message.Kind != QuicRecoveryProtocol.OfferKind);
                    var result = await viewer.ProbeQuicRecovery(message, ct);
                    if (!QuicDatagramAttachment.ValidBudget(result.Width)) throw new IOException("No recovered QUIC carrier");
                    await Wire.Write(control, result, ct);

                    using var pingStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task heartbeat = KeepControlAlive(pingStop.Token);
                    int replies = 0;
                    try
                    {
                        do
                        {
                            message = await SessionControl.Read(control, ct);
                            if (message.Kind == "pong-v2") replies++;
                        }
                        while (message.Kind != AudioRecoveryProtocol.OfferKind);
                        if (message.Width != 2 || readAudio.IsCompleted || Interlocked.Read(ref packets) < 5)
                            throw new IOException("Reliable audio did not survive creation of the new QUIC path");
                        using var upgraded = await viewer.ReattachAudio(message, ct) ??
                                             throw new IOException("Audio did not bind to recovered QUIC");
                        using var decoder = new SystemAudioOpusReceiver();
                        var sample = await decoder.Read(upgraded, ct, viewer.AudioDatagrams);
                        if (sample.Bytes == 0 || !sample.Frame.Discontinuity || video.TransportName != "UDP" || replies == 0)
                            throw new IOException("Recovered QUIC did not deliver fresh audio while control advanced");
                        Console.WriteLine($"PASS Opus audio upgraded on the replacement QUIC video connection; control pongs={replies}");
                    }
                    finally
                    {
                        await pingStop.CancelAsync();
                        await heartbeat;
                    }
                }
                finally
                {
                    await audioStop.CancelAsync();
                    await readAudio;
                }

                async Task KeepControlAlive(CancellationToken stop)
                {
                    try
                    {
                        long sequence = 1;
                        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                        while (await timer.WaitForNextTickAsync(stop))
                            await Wire.Write(control, new("ping-v2", ++sequence), stop);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }

                async Task ReadReliable()
                {
                    using var decoder = new SystemAudioOpusReceiver();
                    try
                    {
                        while (!audioStop.IsCancellationRequested)
                        {
                            await decoder.Read(reliable, audioStop.Token);
                            Interlocked.Increment(ref packets);
                        }
                    }
                    catch (OperationCanceledException) when (audioStop.IsCancellationRequested) { }
                    catch (IOException) { }
                }
            }

            async Task VerifyUpgrade(Stream reliable, SystemAudioOpusReceiver reliableDecoder)
            {
                using var traffic = CancellationTokenSource.CreateLinkedTokenSource(ct);
                long reliablePackets = 0;
                long pingSequence = 2;
                int pongs = 0;
                Task readAudio = DrainReliableAudio();
                Task sendPings = SendPings();
                try
                {
                    long started = Stopwatch.GetTimestamp();
                    Packet unsuccessful = await NextUpgrade();
                    if (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(14))
                        throw new IOException("Upgrade ignored the initial cooldown");
                    using (var rejected = await viewer.ReattachAudio(unsuccessful, ct))
                        if (rejected is not null || viewer.AudioUsesDatagrams)
                            throw new IOException("A blackholed audio path was committed");
                    long packets = Interlocked.Read(ref reliablePackets);
                    await Task.Delay(300, ct);
                    if (Interlocked.Read(ref reliablePackets) <= packets)
                        throw new IOException("Reliable audio stopped after a failed upgrade");
                    SetDatagramLoss(false);

                    started = Stopwatch.GetTimestamp();
                    Packet successful = await NextUpgrade();
                    if (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(28) ||
                        successful.Sequence != unsuccessful.Sequence + 1 || readAudio.IsCompleted)
                        throw new IOException("Failed qualification caused a rapid retry");
                    using var upgraded = await viewer.ReattachAudio(successful, ct) ??
                                         throw new IOException("Healthy audio datagrams did not reattach");
                    using var decoder = new SystemAudioOpusReceiver();
                    var upgradedPath = viewer.AudioDatagrams ?? throw new IOException("Missing upgraded generation");
                    var first = await decoder.Read(upgraded, ct, upgradedPath);
                    if (!first.Frame.Discontinuity || first.Bytes == 0)
                        throw new IOException("Restored audio did not start with fresh media");
                    foreach (int interruption in new[] { 350, 650, 900 })
                    {
                        SetDatagramLoss(true);
                        await Task.Delay(interruption, ct);
                        SetDatagramLoss(false);
                        _ = await decoder.Read(upgraded, ct, upgradedPath);
                        if (!ReferenceEquals(upgradedPath, viewer.AudioDatagrams))
                            throw new IOException("Intermittent loss switched the audio generation");
                    }
                    double maximumVideoGap = TimeSpan.FromSeconds((double)Interlocked.Read(ref maximumVideoGapTicks) / Stopwatch.Frequency).TotalMilliseconds;
                    if (pongs < 10 || viewer.VideoTransportRevision != 0 || maximumVideoGap > 1000 || readAudio.IsFaulted)
                        throw new IOException("Control, video or reliable audio did not survive qualification");
                    Console.WriteLine($"PASS same session UDP audio upgrade after rejected probe and backoff; control pongs={pongs}, video revision=0, maximum video receive gap={maximumVideoGap:F0} ms");
                }
                finally
                {
                    await traffic.CancelAsync();
                    await Task.WhenAll(sendPings, readAudio);
                }

                async Task<Packet> NextUpgrade()
                {
                    while (true)
                    {
                        var packet = await SessionControl.Read(control, ct);
                        switch (packet.Kind)
                        {
                            case "pong-v2":
                                pongs++;
                                break;
                            case AudioRecoveryProtocol.OfferKind:
                            {
                                if (!AudioRecoveryProtocol.IsDatagramOffer(packet))
                                    throw new IOException("Unexpected second reliable fallback");
                                return packet;
                            }
                        }
                    }
                }

                async Task SendPings()
                {
                    try
                    {
                        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                        while (await timer.WaitForNextTickAsync(traffic.Token))
                            await Wire.Write(control, new("ping-v2", ++pingSequence), traffic.Token);
                    }
                    catch (OperationCanceledException) when (traffic.IsCancellationRequested) { }
                }

                async Task DrainReliableAudio()
                {
                    try
                    {
                        while (!traffic.IsCancellationRequested)
                        {
                            await reliableDecoder.Read(reliable, traffic.Token);
                            Interlocked.Increment(ref reliablePackets);
                        }
                    }
                    catch (OperationCanceledException) when (traffic.IsCancellationRequested) { }
                    catch (IOException) { }
                }
            }

            void SetDatagramLoss(bool enabled)
            {
                if (!hostDrop) cut!.DropAudio = enabled;
                else if (enabled) File.WriteAllText(marker, "");
                else File.Delete(marker);
            }

            async Task ReadVideoContinuously()
            {
                long previousArrival = Stopwatch.GetTimestamp();
                while (!stopVideo.IsCancellationRequested)
                {
                    var frame = await video.Read(stopVideo.Token);
                    long arrival = Stopwatch.GetTimestamp();
                    Interlocked.Exchange(ref videoSequence, frame.Sequence);
                    Interlocked.Exchange(ref maximumVideoGapTicks, Math.Max(maximumVideoGapTicks, arrival - previousArrival));
                    previousArrival = arrival;
                }
            }
        }
        catch
        {
            if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            if (fixtureOutput is not null) Console.Error.WriteLine(await fixtureOutput);
            Console.Error.WriteLine(await host.StandardError.ReadToEndAsync());
            throw;
        }
        finally
        {
            if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            File.Delete(marker);
            fixture.Delete();
        }

        async Task<bool> ReadFirstPacket(Stream stream)
        {
            if (opus) return (await new OpusAudioStream().Read(stream, ct)).Discontinuity;
            return (await AudioProtocol.Read(stream, ct)).Discontinuity;
        }

        async Task<JsonElement> ReadEvent(string expected)
        {
            while (await host.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(line[9..]);
                if (document.RootElement.GetProperty("type").GetString() == expected)
                    return document.RootElement.Clone();
            }
            throw new IOException($"Host did not report {expected}");
        }
    }

    private sealed class AudioDatagramCut(IQuicDatagrams inner) : IQuicDatagrams
    {
        public volatile bool DropAudio;
        public Task<int> WaitForBudget(CancellationToken ct) => inner.WaitForBudget(ct);
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => inner.SendAsync(data, ct);
        public async ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken ct)
        {
            while (true)
            {
                var packet = await inner.ReceiveAsync(ct);
                if (!DropAudio || !packet.Span.StartsWith("RDB1"u8)) return packet;
            }
        }
        public void Dispose() => inner.Dispose();
    }
}
