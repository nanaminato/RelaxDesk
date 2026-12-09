using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Smoke.Support;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Smoke.Media;

internal static class VideoSmoke
{
    public static async Task Run(string hostPath, string mode, int targetFrames = 60)
    {
        bool desktopIdle = mode == "--video-desktop-idle";
        bool microphoneNegotiation = mode == "--video-microphone-negotiation";
        bool microphoneLoad = mode == "--video-microphone-load";
        bool microphoneFixture = microphoneLoad || mode == "--video-microphone-fixture";
        if (mode == "--video-desktop") targetFrames = 1;
        if (targetFrames is < 1 or > 1800) throw new ArgumentOutOfRangeException(nameof(targetFrames));
        string backend = mode == "--video-producer-failure" ? "test-producer-failure" : mode == "--video-runtime-fallback" ? "test-runtime-fallback" : mode == "--video-idle-control" ? "test-idle" : mode == "--video-software" ? "test-software" : mode is "--video-hardware" or "--video-recovery" ? "test-hardware" : "dxgi";
        switch (mode)
        {
            case "--video-capture-recovery" or "--video-capture-exhausted":
                backend = mode[8..].Insert(0, "test-");
                break;
            case "--video-control-timeout":
                backend = "test-idle";
                break;
        }

        // The low-entropy H.264 fixture can fit in socket buffers for the
        // entire deadline. Deflate forces actual backpressure on the sender.
        if (mode == "--video-stalled" || microphoneNegotiation) backend = "test-deflate";
        if (microphoneFixture) backend = "test-microphone";
        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start(); int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        var start = ChildProcess.Create(hostPath, "127.0.0.1", port.ToString(), backend);
        using var process = Process.Start(start) ?? throw new IOException("Host launch failed");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(mode == "--video-idle-control" || desktopIdle ? 40 : Math.Max(30, targetFrames / 15 + 10)));
        using var client = new SessionClient { RequestPointerCompression = desktopIdle, OfferMicrophone = microphoneNegotiation || microphoneFixture };
        try
        {
            ChildProcess.Report(process, "host");
            string fingerprint = (await process.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new IOException("No fingerprint")).Split(": ")[1];
            string token = (await process.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new IOException("No token")).Split(": ")[1];
            await process.StandardOutput.ReadLineAsync(timeout.Token);
            // Production startup creates its listener immediately after console identity output.
            await Task.Delay(100, timeout.Token);
            var connecting = client.Connect("127.0.0.1", port, fingerprint, token, timeout.Token);
            string consent = await process.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new IOException("No consent request");
            if (!consent.Contains("APPROVE")) throw new InvalidDataException("Host did not request consent");
            await process.StandardInput.WriteLineAsync("APPROVE"); await process.StandardInput.FlushAsync();
            await connecting;
            if (microphoneFixture)
            {
                if (!client.SupportsMicrophone || client.MicrophoneUnavailable is not null)
                    throw new IOException("Synthetic Host did not negotiate its microphone attachment");
                var systemAudio = client.AudioData ?? throw new IOException("Synthetic Host did not open its system audio attachment");
                long systemAudioSequence = 0;
                async Task CheckSystemAudio(CancellationToken cancellation)
                {
                    var sample = await AudioProtocol.Read(systemAudio, cancellation);
                    if (sample.Sequence <= systemAudioSequence)
                        throw new IOException("System audio stopped advancing during microphone lifecycle changes");
                    systemAudioSequence = sample.Sequence;
                }
                await CheckSystemAudio(timeout.Token);
                await Wire.Write(client.Control, new Packet("ping-v2", 1), timeout.Token);
                Packet initialReply;
                do
                {
                    initialReply = await SessionControl.Read(client.Control, timeout.Token);
                    if (initialReply.Kind is MicrophoneControl.Offer or MicrophoneControl.Status)
                        throw new IOException("Host enabled microphone activity before an explicit request");
                }
                while (initialReply.Kind != "pong-v2" || initialReply.Sequence != 1);
                short[] pcm = Enumerable.Range(0, MicrophoneProtocol.SamplesPerFrame)
                    .Select(i => (short)(12000 * Math.Sin(2 * Math.PI * 600 * i / MicrophoneProtocol.SampleRate))).ToArray();
                long sentMicrophoneBytes = 0;
                async Task SendMicrophoneFrames(Stream stream, MicrophoneOpusEncoder encoder, CancellationToken ct)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        byte[] opus = encoder.Encode(pcm);
                        await MicrophoneProtocol.Write(stream, new(i + 1, i * 200_000, opus), ct);
                        sentMicrophoneBytes += MicrophoneProtocol.HeaderBytes + opus.Length;
                    }
                }
                string? previousTicket = null;
                int nextRequest = 1;
                async Task<(int Request, string Ticket)> RequestMicrophone(bool retryBusy)
                {
                    int request;
                    Packet grant;
                    while (true)
                    {
                        request = nextRequest++;
                        await Wire.Write(client.Control, new(MicrophoneControl.Start, request), timeout.Token);
                        do { grant = await SessionControl.Read(client.Control, timeout.Token); }
                        while (grant.Kind is not (MicrophoneControl.Offer or MicrophoneControl.Status));
                        if (!retryBusy || !MicrophoneControl.IsStatus(grant, request) || grant.Text != "busy") break;
                        await Task.Delay(25, timeout.Token);
                    }
                    if (!MicrophoneControl.IsOffer(grant, request) || grant.Text == previousTicket)
                        throw new IOException("Host did not issue a fresh microphone grant");
                    previousTicket = grant.Text;
                    return (request, grant.Text!);
                }
                if (microphoneLoad)
                {
                    long heartbeat = 1;
                    var window = TimeSpan.FromSeconds(5);
                    async Task Measure(string? stage, CancellationToken ct)
                    {
                        process.Refresh();
                        var cpuStart = process.TotalProcessorTime;
                        long memoryStart = process.WorkingSet64;
                        int videoFrames = 0;
                        var controlRtt = new List<double>(180);
                        var elapsed = Stopwatch.StartNew();
                        while (elapsed.Elapsed < window)
                        {
                            _ = await client.Video.Read(ct);
                            videoFrames++;
                            await CheckSystemAudio(ct);
                            long pingStarted = Stopwatch.GetTimestamp();
                            await Wire.Write(client.Control, new Packet("ping-v2", ++heartbeat), ct);
                            Packet response;
                            do { response = await SessionControl.Read(client.Control, ct); }
                            while (response.Kind != "pong-v2" || response.Sequence != heartbeat);
                            controlRtt.Add(Stopwatch.GetElapsedTime(pingStarted).TotalMilliseconds);
                        }
                        process.Refresh();
                        controlRtt.Sort();
                        if (stage is not null)
                            Console.WriteLine(FormattableString.Invariant(
                                $"Microphone load stage={stage} seconds={elapsed.Elapsed.TotalSeconds:F2} host_cpu_ms={(process.TotalProcessorTime - cpuStart).TotalMilliseconds:F1} host_working_set_start_mib={memoryStart / 1048576d:F2} host_working_set_end_mib={process.WorkingSet64 / 1048576d:F2} video_frames={videoFrames} control_rtt_p50_ms={controlRtt[(controlRtt.Count - 1) / 2]:F3} control_rtt_p95_ms={controlRtt[(int)Math.Ceiling(controlRtt.Count * .95) - 1]:F3}"));
                    }

                    await Measure(null, timeout.Token);
                    await Measure("disabled_before", timeout.Token);
                    var (request, ticket) = await RequestMicrophone(retryBusy: false);
                    await client.RunMicrophoneAttachment(ticket, async (stream, ct) =>
                    {
                        using var encoder = new MicrophoneOpusEncoder();
                        using var sending = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var writer = SendContinuous();
                        try { await Measure("enabled", ct); }
                        finally { await sending.CancelAsync(); }
                        long frames = await writer;
                        if (frames < 200) throw new IOException("Too few microphone frames sent during the measurement");
                        Console.WriteLine($"Microphone load frames={frames} framed_bytes={sentMicrophoneBytes}");
                        await Wire.Write(client.Control, new Packet(MicrophoneControl.Stop, request), ct);
                        if (await stream.ReadAsync(new byte[1], ct) != 0)
                            throw new IOException("Host did not stop the microphone after load measurement");

                        async Task<long> SendContinuous()
                        {
                            long sequence = 0;
                            using var cadence = new PeriodicTimer(TimeSpan.FromMilliseconds(MicrophoneProtocol.FrameDurationMs));
                            try
                            {
                                while (await cadence.WaitForNextTickAsync(sending.Token))
                                {
                                    byte[] opus = encoder.Encode(pcm);
                                    await MicrophoneProtocol.Write(stream, new(sequence + 1, sequence * 200_000, opus), ct);
                                    sequence++;
                                    sentMicrophoneBytes += MicrophoneProtocol.HeaderBytes + opus.Length;
                                }
                            }
                            catch (OperationCanceledException) when (sending.IsCancellationRequested) { }
                            return sequence;
                        }
                    }, timeout.Token);
                    await Measure("disabled_after", timeout.Token);
                    client.Dispose();
                    await process.WaitForExitAsync(timeout.Token);
                    if (process.ExitCode != 0) throw new IOException("Host failed to exit after microphone load measurement");
                    string loadLog = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                    var traffic = System.Text.RegularExpressions.Regex.Matches(loadLog,
                        @"(?m)^channel_traffic [^\r\n]* microphone_rx=([0-9]+)\b");
                    if (!loadLog.Contains("test_microphone_signal_received", StringComparison.Ordinal) ||
                        traffic.Count != 1 || !long.TryParse(traffic[0].Groups[1].Value, out long received) ||
                        received < sentMicrophoneBytes * 95 / 100 || received > sentMicrophoneBytes)
                        throw new IOException("Host did not receive and decode the expected sustained microphone load");
                    Console.WriteLine($"PASS sustained microphone load host_framed_bytes={received}");
                    return;
                }
                for (int cycle = 0; cycle < 2; cycle++)
                {
                    var (request, grant) = await RequestMicrophone(retryBusy: cycle != 0);
                    using var encoder = new MicrophoneOpusEncoder();
                    await client.RunMicrophoneAttachment(grant, async (stream, ct) =>
                    {
                        if (cycle == 0)
                        {
                            int competing = nextRequest++;
                            await Wire.Write(client.Control, new(MicrophoneControl.Start, competing), ct);
                            Packet busy;
                            do { busy = await SessionControl.Read(client.Control, ct); }
                            while (busy.Kind is not (MicrophoneControl.Offer or MicrophoneControl.Status));
                            if (!MicrophoneControl.IsStatus(busy, competing) || busy.Text != "busy")
                                throw new IOException("Host did not reject the concurrent microphone request");
                            await Wire.Write(client.Control, new(MicrophoneControl.Stop, competing), ct);
                        }
                        await SendMicrophoneFrames(stream, encoder, ct);
                        string? line;
                        do { line = await process.StandardOutput.ReadLineAsync(ct); }
                        while (line is not null && !line.Contains("test_microphone_signal_received", StringComparison.Ordinal));
                        if (line is null) throw new IOException("Host stopped before receiving synthetic microphone audio");
                        await CheckSystemAudio(ct);
                        await Wire.Write(client.Control, new(MicrophoneControl.Stop, request), ct);
                        if (await stream.ReadAsync(new byte[1], ct) != 0)
                            throw new IOException("Host did not close the stopped microphone attachment");
                    }, timeout.Token);
                    Packet stopped;
                    do { stopped = await SessionControl.Read(client.Control, timeout.Token); }
                    while (stopped.Kind != MicrophoneControl.Status);
                    if (!MicrophoneControl.IsStatus(stopped, request) || stopped.Text != "stopped")
                        throw new IOException("Host did not acknowledge microphone stop");
                    await CheckSystemAudio(timeout.Token);
                }
                var (idleRequest, idleTicket) = await RequestMicrophone(retryBusy: true);
                Packet? idleStatus = null;
                await client.RunMicrophoneAttachment(idleTicket, async (stream, ct) =>
                {
                    using var idleDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idleDeadline.CancelAfter(TimeSpan.FromSeconds(18));
                    var closed = stream.ReadAsync(new byte[1], idleDeadline.Token).AsTask();
                    long heartbeat = 1;
                    while (!closed.IsCompleted)
                    {
                        _ = await client.Video.Read(idleDeadline.Token);
                        await CheckSystemAudio(idleDeadline.Token);
                        await Wire.Write(client.Control, new Packet("ping-v2", ++heartbeat), idleDeadline.Token);
                        Packet reply;
                        do
                        {
                            reply = await SessionControl.Read(client.Control, idleDeadline.Token);
                            if (reply.Kind == MicrophoneControl.Status) idleStatus = reply;
                        }
                        while (reply.Kind != "pong-v2" || reply.Sequence != heartbeat);
                    }
                    if (await closed != 0)
                        throw new IOException("Host did not close the idle microphone attachment");
                }, timeout.Token);
                while (idleStatus?.Kind != MicrophoneControl.Status)
                    idleStatus = await SessionControl.Read(client.Control, timeout.Token);
                if (!MicrophoneControl.IsStatus(idleStatus, idleRequest) || idleStatus.Text != "timed-out")
                    throw new IOException("Host did not report the idle microphone timeout");
                await CheckSystemAudio(timeout.Token);
                _ = await client.Video.Read(timeout.Token);
                var (_, disconnectTicket) = await RequestMicrophone(retryBusy: true);
                using (var encoder = new MicrophoneOpusEncoder())
                {
                    await client.RunMicrophoneAttachment(disconnectTicket, async (stream, ct) =>
                    {
                        await SendMicrophoneFrames(stream, encoder, ct);
                        string? line;
                        do { line = await process.StandardOutput.ReadLineAsync(ct); }
                        while (line is not null && !line.Contains("test_microphone_signal_received", StringComparison.Ordinal));
                        if (line is null) throw new IOException("Host stopped before the disconnect test");
                        // Leave the microphone transport open and tear down only control.
                        client.Control.Dispose();
                        if (await stream.ReadAsync(new byte[1], ct) != 0)
                            throw new IOException("Host did not close the microphone after control disconnected");
                    }, timeout.Token);
                }
                client.Dispose();
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode != 0) throw new IOException("Host failed to exit after microphone fixture check");
                string finalLog = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                if (!finalLog.Split('\n').Any(line => line.Contains("channel_traffic ", StringComparison.Ordinal) &&
                                                      line.Contains($" microphone_rx={sentMicrophoneBytes} ", StringComparison.Ordinal)))
                    throw new IOException($"Host microphone byte count did not match sent frames ({sentMicrophoneBytes} bytes)");
                Console.WriteLine("PASS Host microphone TLS default-off, start/stop, idle timeout, simultaneous system audio/video, and teardown on control disconnect");
                return;
            }
            if (microphoneNegotiation)
            {
                if (client.SupportsMicrophone || client.MicrophoneUnavailable != "unavailable")
                    throw new IOException("Host advertised an unverified microphone endpoint");
                _ = await client.Video.Read(timeout.Token);
                string[] commands = [MicrophoneControl.QueryStatus, MicrophoneControl.Start, MicrophoneControl.QueryStatus];
                for (int index = 0; index < commands.Length; index++)
                {
                    long sequence = index + 1;
                    await Wire.Write(client.Control, new(commands[index], sequence), timeout.Token);
                    Packet packet;
                    do { packet = await SessionControl.Read(client.Control, timeout.Token); }
                    while (packet.Kind is not (MicrophoneControl.Offer or MicrophoneControl.Status));
                    if (packet.Kind == MicrophoneControl.Offer)
                        throw new IOException("Host issued a microphone ticket for an unavailable endpoint");
                    if (!MicrophoneControl.IsStatus(packet, sequence) || packet.Text != "unavailable")
                        throw new IOException("Host returned an unexpected microphone status");
                }
                _ = await client.Video.Read(timeout.Token);
                client.Dispose();
                await process.WaitForExitAsync(timeout.Token);
                if (process.ExitCode != 0) throw new IOException("Host failed to exit after microphone negotiation check");
                Console.WriteLine("PASS Host microphone status refresh and start denial issue no ticket and preserve video");
                return;
            }
            switch (mode)
            {
                case "--video-control-timeout":
                {
                    _ = await MediaProtocol.Read(client.Media, timeout.Token);
                    var silence = Stopwatch.StartNew();
                    // Leave both sockets open, send no heartbeat. This is not a TCP FIN test.
                    await process.WaitForExitAsync(timeout.Token);
                    string text = await process.StandardOutput.ReadToEndAsync(timeout.Token); Console.WriteLine(text);
                    if (process.ExitCode != 0 || silence.Elapsed.TotalSeconds is < 18 or > 26 || !text.Contains("worker=control-read") || !text.Contains("control channel timed out") || !text.Contains("session_cleanup native_live_resources=0 input_release_attempted=True")) throw new IOException("Silent control peer was not cleaned up within its deadline");
                    Console.WriteLine($"PASS open silent control/media sockets -> bounded disconnect {silence.Elapsed.TotalSeconds:F2}s -> worker join/resource release; no real input injection"); return;
                }
                case "--video-producer-failure" or "--video-capture-exhausted":
                {
                    int frames = 0;
                    try { while (true) { _ = await MediaProtocol.Read(client.Media, timeout.Token); frames++; } }
                    catch (IOException) { }
                    client.Dispose(); await process.WaitForExitAsync(timeout.Token);
                    string text = await process.StandardOutput.ReadToEndAsync(timeout.Token); Console.WriteLine(text);
                    if (mode == "--video-capture-exhausted")
                    {
                        if (process.ExitCode != 0 || frames != 4 || !text.Contains("state=Failed attempt=3") || !text.Contains("first_reason=Injected capture access loss attempt 1") || !text.Contains("terminal_stage=capture-frame") || text.Split("state=Recovering").Length != 4 || !text.Contains("session_cleanup native_live_resources=0"))
                            throw new IOException("Capture retry budget/original failure/cleanup was not preserved");
                        Console.WriteLine("PASS capture recovery exhausted after three attempts; initial and terminal causes retained; bounded host exit"); return;
                    }
                    if (process.ExitCode != 0 || frames != 4 || !text.Contains("session_end worker=capture-encode stage=encode-submit completed_frames=4") || !text.Contains("error_type=InvalidDataException") || !text.Contains("Session ended: Injected producer failure after four frames")) throw new IOException("Producer failure was lost/misattributed");
                    Console.WriteLine("PASS four-frame producer fault preserves original stage/type/message instead of ChannelClosedException; joined and cleanly disconnected"); return;
                }
            }

            if (mode == "--video-idle-control" || desktopIdle)
            {
                _ = await client.Video.Read(timeout.Token);
                using var sampling = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                int received = 0;
                async Task DrainDesktop()
                {
                    try { while (true) { _ = await client.Video.Read(sampling.Token); received++; } }
                    catch (OperationCanceledException) when (sampling.IsCancellationRequested) { }
                }
                var drain = desktopIdle ? DrainDesktop() : Task.CompletedTask;
                var idle = Stopwatch.StartNew(); long sequence = 0;
                try
                {
                    while (idle.Elapsed.TotalSeconds < 25)
                    {
                        await Wire.Write(client.Control, new Packet("ping-v2", ++sequence), timeout.Token);
                        var pong = await Wire.Read(client.Control, timeout.Token);
                        if (pong.Kind != "pong-v2" || pong.Sequence != sequence || process.HasExited) throw new IOException("Idle authenticated session ended unexpectedly");
                        await Task.Delay(250, timeout.Token);
                    }
                }
                finally { sampling.Cancel(); await drain; }
                client.Dispose(); await process.WaitForExitAsync(timeout.Token);
                Console.WriteLine(await process.StandardOutput.ReadToEndAsync(timeout.Token));
                if (process.ExitCode != 0) throw new IOException("Idle peer cleanup failed");
                Console.WriteLine(desktopIdle
                    ? $"PASS headless real desktop sample {idle.Elapsed.TotalSeconds:F2}s, post_first_frames={received}, pings={sequence}; no rendering or input"
                    : $"PASS idle media + authenticated control remains alive {idle.Elapsed.TotalSeconds:F2}s beyond 15s binding deadline; pings={sequence}; no input, no physical desktop/GPU Present claim");
                return;
            }
            if (mode == "--video-stalled")
            {
                var stall = Stopwatch.StartNew(); int pings = 0; var rtt = new List<double>();
                try { while (stall.Elapsed.TotalSeconds < 12) { var timer = Stopwatch.StartNew(); await Wire.Write(client.Control, new Packet("ping-v2", ++pings), timeout.Token); var pong = await Wire.Read(client.Control, timeout.Token); if (pong.Kind != "pong-v2") throw new IOException("Wrong control response"); rtt.Add(timer.Elapsed.TotalMilliseconds); await Task.Delay(20, timeout.Token); } }
                catch (IOException) { }
                client.Dispose(); await process.WaitForExitAsync(timeout.Token); string text = await process.StandardOutput.ReadToEndAsync(timeout.Token); Console.WriteLine(text);
                if (process.ExitCode != 0 || pings < 10 || stall.Elapsed.TotalSeconds >= 12 || !text.Contains("worker=media-send") || !text.Contains("session_cleanup native_live_resources=0")) throw new IOException("Stalled media did not disconnect within bounded time");
                rtt.Sort(); Console.WriteLine($"PASS unread media -> bounded host disconnect {stall.Elapsed.TotalSeconds:F2}s; concurrent control samples={rtt.Count} p95_ms={rtt[(int)Math.Ceiling(rtt.Count * .95) - 1]:F2}; no remote input injected"); return;
            }
            using var running = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            int requestKeyframe = 0;
            var pingTimes = new ConcurrentBag<double>();
            var ping = Task.Run(async () =>
            {
                long sequence = 0;
                while (!running.IsCancellationRequested)
                {
                    var timer = Stopwatch.StartNew();
                    await Wire.Write(client.Control, new Packet("ping-v2", ++sequence), running.Token);
                    var pong = await Wire.Read(client.Control, running.Token);
                    if (pong.Kind != "pong-v2" || pong.Sequence != sequence) throw new InvalidDataException("Control round-trip mismatch");
                    pingTimes.Add(timer.Elapsed.TotalMilliseconds);
                    if (Interlocked.Exchange(ref requestKeyframe, 0) != 0) await Wire.Write(client.Control, new Packet("keyframe-v2", ++sequence), running.Token);
                    await Task.Delay(10, running.Token);
                }
            });
            var receive = Task.Factory.StartNew(() =>
            {
                using var decoder = new MediaDecoder(() => Interlocked.Exchange(ref requestKeyframe, 1), Console.WriteLine);
                var metrics = new PipelineMetrics(); var interval = Stopwatch.StartNew(); double last = 0;
                int decoded = 0; bool gpuEncoder = false, gpuDecoder = false, gap = false, recovered = false, sawHardware = false, sawSoftwareAfterHardware = false; int lastGeneration = 0;
                while (decoded < targetFrames)
                {
                    var frame = MediaProtocol.Read(client.Media, running.Token).GetAwaiter().GetResult();
                    switch (mode)
                    {
                        case "--video-capture-recovery" when frame.Sequence == 5 && !frame.KeyFrame:
                            throw new IOException("First frame after capture rebuild was not IDR");
                        case "--video-recovery" when !gap && decoded == 15:
                            gap = true; continue;
                    }

                    if (frame.Codec != MediaCodec.H264) throw new InvalidDataException("H264 was not selected");
                    var pixels = decoder.Decode(frame);
                    if (pixels is null) continue;
                    if (gap && !recovered) { if (!frame.KeyFrame) throw new InvalidDataException("Decoded delta frame after a gap"); recovered = true; }
                    decoded++; gpuEncoder = frame.HardwareEncoded; gpuDecoder = pixels.HardwareDecoded;
                    if (gpuEncoder) sawHardware = true; else if (sawHardware) sawSoftwareAfterHardware = true;
                    lastGeneration = decoder.Generation;
                    if (mode == "--video-hardware" && (!gpuEncoder || !gpuDecoder)) throw new InvalidDataException("Hardware test silently fell back to software");
                    metrics.Add("capture_or_test_generation", frame.CaptureMicroseconds / 1000d); metrics.Add("encode", frame.EncodeMicroseconds / 1000d); metrics.Add("decode_with_readback", pixels.DecodeMilliseconds);
                    double now = interval.Elapsed.TotalMilliseconds; if (last > 0) metrics.Add("frame_interval", now - last); last = now;
                    metrics.Frame(MediaProtocol.HeaderSize + frame.Metadata.Length + frame.Data.Length);
                    if (pixels.Pixels.Length != checked(frame.Width * frame.Height * 4)) throw new InvalidDataException("Decoded size mismatch");
                }
                Console.WriteLine($"PASS authenticated production Host -> shared Viewer decoder; mode={mode} hardware_encode={gpuEncoder} hardware_decode={gpuDecoder} " + metrics.Report(0, 0));
                switch (mode)
                {
                    case "--video-runtime-fallback":
                    {
                        if (!sawHardware || !sawSoftwareAfterHardware || lastGeneration < 2) throw new IOException("Hardware runtime failure did not recover via a fresh software H264 stream");
                        Console.WriteLine("PASS hardware encoder runtime failure -> one software H264 fallback -> decoder reinitialization -> continued authenticated video");
                        break;
                    }
                    case "--video-recovery":
                    {
                        if (!recovered) throw new InvalidDataException("No recovery after simulated gap"); Console.WriteLine("PASS simulated media sequence gap -> authenticated keyframe request -> decoder reset/IDR recovery");
                        break;
                    }
                }
            }, running.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var first = await Task.WhenAny(receive, ping);
            try { await first; }
            finally { running.Cancel(); client.Dispose(); try { await Task.WhenAll(receive, ping); } catch (Exception) when (receive.IsCompletedSuccessfully) { } }
            if (!receive.IsCompletedSuccessfully) throw new IOException("Video receiver did not complete");
            double[] samples = pingTimes.Order().ToArray();
            if (samples.Length == 0) throw new IOException("No concurrent control response");
            Console.WriteLine($"PASS concurrent TLS control; samples={samples.Length} rtt_p50_ms={samples[(int)Math.Ceiling(samples.Length * .5) - 1]:F2} rtt_p95_ms={samples[(int)Math.Ceiling(samples.Length * .95) - 1]:F2} rtt_max_ms={samples[^1]:F2}; physical Present/input injection not tested");
            await process.WaitForExitAsync(timeout.Token);
            string output = await process.StandardOutput.ReadToEndAsync(timeout.Token); Console.WriteLine(output);
            if (mode == "--video-capture-recovery" && (!output.Contains("state=Recovering attempt=1") || !output.Contains("state=Recovered attempt=1 completed_frames=5 keyframe=True") || output.Contains("state=Failed"))) throw new IOException("Capture recovery did not publish a fresh keyframe");
            if (!GraphicsDiagnostics.Resources().Empty) throw new IOException("Decoder resources leaked after video test");
            if (process.ExitCode != 0) throw new IOException(await process.StandardError.ReadToEndAsync(timeout.Token));
            Console.WriteLine("PASS v2 peer disconnect / host clean exit");
        }
        catch
        {
            client.Dispose();
            if (!process.HasExited) { try { await process.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { } }
            if (process.HasExited) { Console.Error.WriteLine(await process.StandardOutput.ReadToEndAsync()); Console.Error.WriteLine(await process.StandardError.ReadToEndAsync()); }
            throw;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}