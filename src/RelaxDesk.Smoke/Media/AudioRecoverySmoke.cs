using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using RelaxDesk.Core;
using RelaxDesk.Windows;

internal static class AudioRecoverySmoke
{
    public static async Task Run(string hostPath, bool opus = false, bool datagrams = false, bool quicStream = false, bool udpUnavailable = false)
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
        start.Environment["RELAXDESK_TEST_AUDIO_CUT_FILE"] = marker;
        using var host = Process.Start(start) ?? throw new IOException("Host launch failed");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        AudioDatagramCut? cut = null;
        using var viewer = new SessionClient
        {
            Network = datagrams || quicStream || udpUnavailable ? NetworkMode.Auto : NetworkMode.Tcp,
            ConnectQuic = datagrams ? (endpoint, certificate) => cut = new(WindowsQuicDatagrams.Connect(endpoint, certificate))
                : quicStream ? WindowsQuicDatagrams.Connect
                : udpUnavailable ? (_, _) => throw new IOException("Injected UDP failure") : null,
            RequestQuicAttachments = quicStream,
            RequestAudioDatagrams = datagrams,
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
            long videoSequence = firstVideo.Sequence;
            using var stopVideo = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task videoReader = Task.CompletedTask;
            long cutAt = 0;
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
                cut.DropAudio = true;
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
            using var replacement = await viewer.ReattachAudio(offer, ct);
            bool recovered = await ReadFirstPacket(replacement);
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
            if (datagrams)
            {
                if (viewer.AudioUsesDatagrams || viewer.Video.TransportName != "UDP" || Interlocked.Read(ref videoSequence) <= firstVideo.Sequence)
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

            async Task ReadVideoContinuously()
            {
                while (!stopVideo.IsCancellationRequested)
                    Interlocked.Exchange(ref videoSequence, (await video.Read(stopVideo.Token)).Sequence);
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

    sealed class AudioDatagramCut(IQuicDatagrams inner) : IQuicDatagrams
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
