using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Connection;
using RelaxDesk.Host.Session;
using RelaxDesk.Session.Broker;
using RelaxDesk.Windows.Audio;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Smoke.Media;

internal static class MicrophoneSmoke
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    public static void MeasureDesktopCheck()
    {
        const int samples = 2000;
        for (int i = 0; i < 100; i++) WindowsSessionAccess.EnsureAllowed();
        var timings = new double[samples];
        using var process = Process.GetCurrentProcess();
        var beforeCpu = process.TotalProcessorTime;
        long beforeAllocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < samples; i++)
        {
            long started = Stopwatch.GetTimestamp();
            WindowsSessionAccess.EnsureAllowed();
            timings[i] = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAllocated;
        double cpu = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
        Array.Sort(timings);
        Console.WriteLine(FormattableString.Invariant(
            $"Desktop permission checks={samples} p50_us={timings[samples / 2 - 1]:F1} p95_us={timings[samples * 95 / 100 - 1]:F1} cpu_ms={cpu:F1} allocated_bytes_per_check={allocated / (double)samples:F1}"));
    }

    public static bool CheckVirtualEndpoint(bool expectSignal, int? toneHz = null, int seconds = 3,
        bool raw = false, bool exclusive = false, bool formatOnly = false) =>
        CheckEndpoint(expectSignal, toneHz, seconds, virtualEndpoint: true, deviceId: null, raw, exclusive, formatOnly);

    public static bool CheckLocalEndpoint(string? deviceId) =>
        CheckEndpoint(expectSignal: true, toneHz: null, seconds: 3, virtualEndpoint: false, deviceId,
            raw: false, exclusive: false);

    public static async Task CheckMissingDevice()
    {
        using var output = new MemoryStream();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var elapsed = Stopwatch.StartNew();
        try
        {
            await using var capture = new MicrophoneCaptureWorker(MissingEndpoint(), MicrophoneProtocol.DefaultBitrate, deadline.Token);
            await capture.Send(output, deadline.Token);
            throw new IOException("Missing WASAPI endpoint did not report bounded recovery without audio");
        }
        catch (MicrophoneDeviceUnavailableException) when (!deadline.IsCancellationRequested &&
                                                           elapsed.Elapsed >= TimeSpan.FromSeconds(10) && output.Length == 0)
        {
            Console.WriteLine($"PASS WASAPI missing endpoint recovered no audio and timed out after {elapsed.Elapsed.TotalSeconds:F1} s");
        }

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var replacement = new MicrophoneCaptureWorker(MissingEndpoint(), MicrophoneProtocol.DefaultBitrate, stop.Token);
        while (!replacement.Recovering)
        {
            if (replacement.Completion.IsCompleted) await replacement.Completion;
            await Task.Delay(25, stop.Token);
        }
        var recovery = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(3), stop.Token);
        replacement.SelectDevice(MissingEndpoint());
        await Task.Delay(TimeSpan.FromSeconds(10.5) - recovery.Elapsed, stop.Token);
        if (replacement.Completion.IsCompleted || !replacement.Recovering || replacement.GetSendStatistics().Frames != 0)
            throw new IOException("Switching WASAPI endpoints failed to reset recovery");
        await stop.CancelAsync();
        await replacement.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Console.WriteLine("PASS WASAPI endpoint switch reset recovery and cancellation stopped capture");

        static string MissingEndpoint() => "{0.0.1.00000000}." + Guid.NewGuid().ToString("B");
    }

    private static bool CheckEndpoint(bool expectSignal, int? toneHz, int seconds, bool virtualEndpoint,
        string? deviceId, bool raw, bool exclusive, bool formatOnly = false)
    {
        var duration = TimeSpan.FromSeconds(seconds);
        string label = virtualEndpoint ? "Virtual microphone" : "Local microphone";
        bool passed = false;
        var thread = new Thread(() =>
        {
            string stage = "identity";
            string mode = exclusive ? "exclusive" : raw ? "raw" : "shared";
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                using var process = Process.GetCurrentProcess();
                var token = identity.AccessToken;
                uint tokenSession = LocalAgentPipe.ReadTokenSessionId(token);
                if (tokenSession != process.SessionId)
                    throw new IOException("The probe token belongs to a different Windows session");
                long logon = LocalAgentPipe.ReadAuthenticationId(token);
                string userKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    identity.User?.Value ?? throw new IOException("The probe has no Windows user SID"))))[..16];
                Console.WriteLine($"{label} probe session={process.SessionId} logon={logon:X16} user_key={userKey}");
                if (virtualEndpoint)
                {
                    const string endpointName = "RelaxDesk Virtual Microphone";
                    stage = "enumerate";
                    var matches = WindowsAudio.ListMicrophones().Where(device =>
                        device.Name.Equals(endpointName, StringComparison.OrdinalIgnoreCase) ||
                        device.Name.EndsWith($"({endpointName})", StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length != 1)
                    {
                        Console.Error.WriteLine($"Expected one active RelaxDesk WASAPI capture endpoint, found {matches.Length}");
                        return;
                    }
                    deviceId = matches[0].Id;
                    string endpointKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(deviceId)))[..16];
                    Console.WriteLine($"{label} endpoint_key={endpointKey}");
                }

                if (formatOnly)
                {
                    stage = "mix-format";
                    var format = WindowsAudio.ReadMicrophoneMixFormat(deviceId!, Console.WriteLine);
                    passed = format.Rate == MicrophoneProtocol.SampleRate && format.Channels == 1;
                    Console.WriteLine($"{label} WASAPI mix rate={format.Rate} channels={format.Channels} bits={format.Bits} tag=0x{format.Tag:X4} result={(passed ? "PASS" : "FAIL")}");
                    return;
                }

                using var ready = new AutoResetEvent(false);
                stage = "open";
                if (virtualEndpoint) Console.WriteLine($"{label} WASAPI opening utc={DateTimeOffset.UtcNow:O} mode={mode}");
                using var capture = exclusive ? WindowsAudio.OpenExclusiveMicrophone(deviceId!, ready) :
                    raw ? WindowsAudio.OpenRawMicrophone(deviceId!, ready) : WindowsAudio.OpenMicrophone(deviceId, ready);
                stage = "capture";
                int samples = 0, nonzero = 0, notifications = 0, discontinuities = 0;
                var tone = toneHz is int frequency ? new ToneProbe(frequency) : null;
                string? timingPath = virtualEndpoint ? Environment.GetEnvironmentVariable("RELAXDESK_WASAPI_PACKET_LOG") : null;
                List<MicrophonePacketTiming>? timings = string.IsNullOrEmpty(timingPath) ? null : new(512);
                Action<MicrophonePacketTiming>? observe = timings is null ? null : timings.Add;
                List<(long Start, long End, bool Signaled)>? waits = timings is null ? null : new(512);
                uint nativeThread = waits is null ? 0 : GetCurrentThreadId();
                long anchorQpc = waits is null ? 0 : Stopwatch.GetTimestamp();
                var anchorUtc = waits is null ? default : DateTimeOffset.UtcNow;
                if (timings is not null)
                    Console.WriteLine($"{label} WASAPI buffer_frames={capture.CaptureBufferFrames} mmcss={capture.HasAudioScheduling}");
                Console.WriteLine($"{label} WASAPI ready utc={DateTimeOffset.UtcNow:O} duration_seconds={seconds} mode={mode}" +
                                  (toneHz is int expectedFrequency ? $" tone_hz={expectedFrequency}" : ""));
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed < duration)
                {
                    long waitStart = waits is null ? 0 : Stopwatch.GetTimestamp();
                    bool signaled = ready.WaitOne(100);
                    waits?.Add((waitStart, Stopwatch.GetTimestamp(), signaled));
                    if (!signaled) continue;
                    notifications++;
                    while (elapsed.Elapsed < duration && capture.ReadMicrophone(observe) is { } packet)
                    {
                        // The first packet can describe the stream's initial boundary.
                        if (samples > 0 && packet.Discontinuity) discontinuities++;
                        samples += packet.Samples.Length;
                        tone?.Append(packet.Samples);
                        foreach (short sample in packet.Samples)
                            if (sample != 0) nonzero++;
                        if (exclusive) break;
                    }
                }
                passed = notifications >= 2 && samples >= (seconds - 1) * MicrophoneProtocol.SampleRate &&
                         (expectSignal ? nonzero > 0 : nonzero == 0 && discontinuities == 0);
                if (tone is not null) passed &= tone.Matches >= 25 * (seconds - 1) && tone.MaximumGap <= 25 && discontinuities == 0;
                Console.WriteLine($"{label} WASAPI utc={DateTimeOffset.UtcNow:O} notifications={notifications} samples={samples} nonzero={nonzero} discontinuities={discontinuities} tone_frames={tone?.Matches ?? 0} max_tone_gap_frames={tone?.MaximumGap ?? 0} result={(passed ? "PASS" : "FAIL")}");
                if (timings is not null)
                {
                    using var writer = new StreamWriter(timingPath!);
                    writer.WriteLine($"qpc_frequency,{Stopwatch.Frequency}");
                    writer.WriteLine("read_started_qpc,buffer_returned_qpc,released_qpc,device_position,clock_100ns,frames,flags");
                    foreach (var packet in timings)
                        writer.WriteLine($"{packet.ReadStarted},{packet.BufferReturned},{packet.Released},{packet.DevicePosition},{packet.Clock100Ns},{packet.Frames},{packet.Flags}");
                    using var waitWriter = new StreamWriter(timingPath + ".waits.csv");
                    waitWriter.WriteLine($"thread_id,{nativeThread},anchor_qpc,{anchorQpc},anchor_utc,{anchorUtc:O},qpc_frequency,{Stopwatch.Frequency}");
                    waitWriter.WriteLine("start_qpc,end_qpc,signaled");
                    foreach (var wait in waits!)
                        waitWriter.WriteLine($"{wait.Start},{wait.End},{wait.Signaled}");
                }
            }
            catch (WindowsSessionUnavailableException error)
            {
                if (error.Data["WasapiOperation"] is string operation)
                    Console.Error.WriteLine($"{label} failed call={operation}");
                Console.Error.WriteLine($"{label} WASAPI stage={stage} reason=interactive-desktop-unavailable detail={error.Reason}");
            }
            catch (Exception error)
            {
                if (error.Data["WasapiOperation"] is string operation)
                    Console.Error.WriteLine($"{label} failed call={operation}");
                Console.Error.WriteLine($"{label} WASAPI stage={stage} utc={DateTimeOffset.UtcNow:O} mode={mode} type={error.GetType().Name} HRESULT=0x{error.HResult:X8}");
            }
        }) { IsBackground = true, Name = "RelaxDesk virtual microphone verification" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(duration + TimeSpan.FromSeconds(9)))
        {
            Console.Error.WriteLine($"{label} WASAPI check timed out");
            return false;
        }
        return passed;
    }

    private sealed class ToneProbe
    {
        private readonly double[] _sine = new double[MicrophoneProtocol.SamplesPerFrame];
        private readonly double[] _cosine = new double[MicrophoneProtocol.SamplesPerFrame];
        private int _index, _consecutiveMisses;
        private double _real, _imaginary, _energy;
        public int Matches { get; private set; }
        public int MaximumGap { get; private set; }

        public ToneProbe(int frequency)
        {
            for (int i = 0; i < _sine.Length; i++)
                (_sine[i], _cosine[i]) = Math.SinCos(2 * Math.PI * frequency * i / MicrophoneProtocol.SampleRate);
        }

        public void Append(ReadOnlySpan<short> samples)
        {
            foreach (short value in samples)
            {
                _real += value * _cosine[_index];
                _imaginary += value * _sine[_index];
                _energy += (double)value * value;
                if (++_index != _sine.Length) continue;
                if (_energy >= _sine.Length * 10000d &&
                    2 * (_real * _real + _imaginary * _imaginary) >= _energy * _sine.Length * 0.65)
                {
                    Matches++;
                    _consecutiveMisses = 0;
                }
                else MaximumGap = Math.Max(MaximumGap, ++_consecutiveMisses);
                _index = 0;
                _real = _imaginary = _energy = 0;
            }
        }
    }

    public static void ListDevices(bool defaults = false)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (!defaults) Console.WriteLine($"WASAPI capture devices={WindowsAudio.ListMicrophones().Count}");
                else
                {
                    string[] roles = ["console", "multimedia", "communications"];
                    var ids = WindowsAudio.ReadDefaultMicrophoneIds();
                    for (int i = 0; i < roles.Length; i++)
                    {
                        string key = ids[i] is { } id ? Convert.ToHexString(SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(id)))[..16] : "none";
                        Console.WriteLine($"WASAPI default capture role={roles[i]} endpoint_key={key}");
                    }
                }
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new IOException("WASAPI microphone enumeration failed", failure);
    }

    public static async Task Run(string? fixturePath = null, bool codecOnly = false)
    {
        bool timestampFallback = false;
        if (WindowsAudio.MicrophoneTimestampBoundary(false, false, ref timestampFallback) ||
            !WindowsAudio.MicrophoneTimestampBoundary(false, true, ref timestampFallback) ||
            WindowsAudio.MicrophoneTimestampBoundary(false, true, ref timestampFallback) ||
            !WindowsAudio.MicrophoneTimestampBoundary(true, true, ref timestampFallback) ||
            !WindowsAudio.MicrophoneTimestampBoundary(false, false, ref timestampFallback))
            throw new IOException("Unexpected WASAPI timestamp source boundary");
        const long cutoff = 100 * TimeSpan.TicksPerMillisecond;
        if (MicrophoneCaptureWorker.IsStaleCapture(100, 100 + cutoff) ||
            !MicrophoneCaptureWorker.IsStaleCapture(100, 101 + cutoff) ||
            MicrophoneCaptureWorker.IsStaleCapture(101, 100))
            throw new IOException("Unexpected microphone capture age cutoff");
        if (!MicrophoneCaptureWorker.CanRecover(unchecked((int)0x88890010)) ||
            !MicrophoneCaptureWorker.CanRecover(unchecked((int)0x88890026)) ||
            !MicrophoneCaptureWorker.CanRecover(unchecked((int)0x8889000a)) ||
            MicrophoneCaptureWorker.CanRecover(unchecked((int)0x80070005)))
            throw new IOException("Unexpected microphone recovery classification");
        using (var disconnected = new SessionClient())
        {
            bool captureStarted = false;
            bool rejected = false;
            try
            {
                await MicrophoneCaptureWorker.RunForSession(disconnected, new string('a', 64), null,
                    MicrophoneProtocol.DefaultBitrate, 1, false, _ => captureStarted = true, CancellationToken.None);
            }
            catch (InvalidOperationException) when (!captureStarted) { rejected = true; }
            if (!rejected) throw new IOException("Disconnected session accepted microphone capture");
        }
        int sampleCount = MicrophoneProtocol.SamplesPerFrame;
        var signal = new short[sampleCount];
        var decoded = new short[sampleCount];
        for (int i = 0; i < signal.Length; i++) signal[i] = (short)(16000 * Math.Sin(i * Math.PI * 440 / 24000));
        var matchingTone = new ToneProbe(440);
        var unrelatedTone = new ToneProbe(1000);
        matchingTone.Append(signal.AsSpan(0, 123));
        matchingTone.Append(signal.AsSpan(123));
        unrelatedTone.Append(signal);
        if (matchingTone.Matches != 1 || unrelatedTone.Matches != 0)
            throw new IOException("Microphone test tone classifier failed");
        matchingTone.Append(decoded);
        matchingTone.Append(decoded);
        matchingTone.Append(signal);
        matchingTone.Append(decoded);
        if (matchingTone.Matches != 2 || matchingTone.MaximumGap != 2)
            throw new IOException("Microphone test tone gap classifier failed");
        using var encoder = new MicrophoneOpusEncoder();
        using var decoder = new MicrophoneOpusDecoder();

        for (int i = 0; i < 100; i++) decoder.Decode(encoder.Encode(signal), decoded);
        using var process = Process.GetCurrentProcess();
        var initialCpu = process.TotalProcessorTime;
        long payload = 0;
        const int samples = 2000;
        var timings = new double[samples];
        process.Refresh();
        long initialWorkingSet = process.WorkingSet64;
        long initialAllocation = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < samples; i++)
        {
            long started = Stopwatch.GetTimestamp();
            byte[] packet = encoder.Encode(signal);
            payload += packet.Length;
            decoder.Decode(packet, decoded);
            timings[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        double cpu = (process.TotalProcessorTime - initialCpu).TotalMilliseconds;
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - initialAllocation;
        process.Refresh();
        double workingSetDeltaMiB = (process.WorkingSet64 - initialWorkingSet) / 1048576d;
        Array.Sort(timings);
        if (!decoded.Any(sample => sample != 0)) throw new IOException("Opus decoded silence");
        decoder.Decode([], decoded);
        decoder.Reset();
        decoder.Decode([], decoded);
        if (decoded.Any(sample => sample != 0)) throw new IOException("Opus retained concealment audio after reset");
        encoder.SetBitrate(16000);
        var smaller = encoder.Encode(signal);
        if (smaller.Length is <= 0 or > MicrophoneProtocol.MaximumPacketBytes)
            throw new IOException("Opus bitrate change produced an invalid frame");
        encoder.Reset();
        using (var fresh = new MicrophoneOpusEncoder(16000))
        {
            if (!encoder.Encode(signal).AsSpan().SequenceEqual(fresh.Encode(signal)))
                throw new IOException("Opus encoder retained microphone history after reset");
        }
        const int reducedFrames = 200;
        long reducedPayload = 0;
        for (int i = 0; i < reducedFrames; i++) reducedPayload += encoder.Encode(signal).Length;
        if (reducedPayload * samples >= payload * reducedFrames)
            throw new IOException("Reduced Opus bitrate did not reduce the test signal payload");
        if (codecOnly)
        {
            await CheckCaptureBoundary(fixturePath);
            await CheckCaptureBoundary(fixturePath: null, bufferedBacklog: true);
            await CheckInvalidOpusFrame();
            await CheckAttachmentTargetChange();
            await CheckIdleAttachment();
            Console.WriteLine("PASS microphone Opus codec, Host RDM2 playout and attachment revocation");
            double mediaDurationMs = samples * MicrophoneProtocol.FrameDurationMs;
            Console.WriteLine(FormattableString.Invariant(
                $"Synthetic codec frames={samples} codec_ms_p95={timings[(int)(samples * .95) - 1]:F3} cpu_ms={cpu:F1} managed_alloc_bytes_per_frame={allocatedBytes / (double)samples:F1} working_set_delta_mib={workingSetDeltaMiB:F2} payload_kbit_s={payload * 8 / mediaDurationMs:F1} framed_kbit_s={(payload + samples * MicrophoneProtocol.HeaderBytes) * 8 / mediaDurationMs:F1}"));
            double reducedDurationMs = reducedFrames * MicrophoneProtocol.FrameDurationMs;
            Console.WriteLine(FormattableString.Invariant(
                $"Synthetic codec target_kbit_s=16 frames={reducedFrames} payload_kbit_s={reducedPayload * 8 / reducedDurationMs:F1} framed_kbit_s={(reducedPayload + reducedFrames * MicrophoneProtocol.HeaderBytes) * 8 / reducedDurationMs:F1}"));
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var certificate = SessionCertificate.Create();
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var admission = new MicrophoneAdmission();
        var target = new MicrophoneScope(Guid.NewGuid(), 1, "S-1-5-21-1-2-3-1001", 123);
        MicrophoneScope currentTarget = target;
        var offer = admission.Offer(target, hostApproved: true, viewerStarted: true)!;
        bool sinkSilent = true, bound = false, revoked = false;
        var requests = new List<byte[]>();
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new AttachmentRouter();
        var staleTone = new ToneProbe(1000);
        var currentTone = new ToneProbe(440);
        short[] staleSignal = Enumerable.Range(0, sampleCount)
            .Select(i => (short)(16000 * Math.Sin(2 * Math.PI * 1000 * i / MicrophoneProtocol.SampleRate))).ToArray();

        async Task Route()
        {
            var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            bool routed = false;
            try
            {
                socket.NoDelay = true;
                routed = await router.RouteStream(socket.GetStream(), MicrophoneAttachment.BindKind, certificate, timeout.Token);
                if (!routed) throw new IOException("Host did not route the microphone stream");
            }
            finally { if (!routed) socket.Dispose(); }
        }

        ValueTask<VirtualMicrophoneProducer> CreateProducer(MicrophoneOffer grant, Func<bool> authorized, CancellationToken lifetime)
        {
            lifetime.ThrowIfCancellationRequested();
            if (!ReferenceEquals(grant, offer) || !authorized())
                throw new UnauthorizedAccessException("Unexpected microphone offer at the producer");
            var producer = new VirtualMicrophoneProducer(bytes =>
            {
                if (BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]) != 1 || revoked)
                    throw new IOException("Unexpected producer epoch or operation after revoke");
                requests.Add(bytes.ToArray());
                switch (bytes[4])
                {
                    case VirtualMicrophoneProducerProtocol.Bind when !bound:
                        bound = true;
                        break;
                    case VirtualMicrophoneProducerProtocol.Write when bound:
                        var pcm = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(
                            bytes[VirtualMicrophoneProducerProtocol.HeaderBytes..]);
                        staleTone.Append(pcm);
                        currentTone.Append(pcm);
                        if (staleTone.Matches != 0) throw new IOException("Host delivered a stale tone over the TLS attachment");
                        if (currentTone.Matches != 0)
                        {
                            sinkSilent = false;
                            heard.TrySetResult();
                        }
                        break;
                    case VirtualMicrophoneProducerProtocol.Revoke when bound:
                        revoked = sinkSilent = true;
                        cleared.TrySetResult();
                        break;
                    default: throw new IOException("Unexpected producer operation");
                }
            }, Stream.Null, 1);
            return ValueTask.FromResult(producer);
        }

        var receiver = HostMicrophoneAttachment.RunWithProducer(router, admission, offer, () => Volatile.Read(ref currentTarget),
            (ticket, _) =>
            {
                published.SetResult(ticket);
                return Task.CompletedTask;
            }, CreateProducer, timeout.Token);
        var route = Route();
        double loopbackMs;
        using (var socket = new TcpClient { NoDelay = true })
        {
            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
            using var tls = new SslStream(socket.GetStream(), false, (_, remote, _, _) =>
                remote?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "RelaxDesk" }, timeout.Token);
            await MicrophoneAttachment.Connect(tls, await published.Task.WaitAsync(timeout.Token), timeout.Token);
            using var staleEncoder = new MicrophoneOpusEncoder();
            await MicrophoneProtocol.Write(tls, new(1, 0, staleEncoder.Encode(staleSignal)), timeout.Token);
            encoder.Reset();
            long sentAt = Stopwatch.GetTimestamp();
            for (int i = 0; i < 3; i++)
                await MicrophoneProtocol.Write(tls, new(i + 2, 2_000_000 + i * 200_000, encoder.Encode(signal)), timeout.Token);
            await heard.Task.WaitAsync(timeout.Token);
            loopbackMs = Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds;
            // The same Windows account starts a different logon while its old
            // attachment is still open. Only the Host supplies this identity.
            Volatile.Write(ref currentTarget, target with { LogonId = target.LogonId + 1 });
            await cleared.Task.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            // Keep the Viewer open until Host cleanup finishes. A Viewer FIN
            // would hide a receiver still waiting for the next microphone frame.
            await receiver.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            if (await tls.ReadAsync(new byte[1], timeout.Token) != 0)
                throw new IOException("Host kept the revoked microphone attachment open");
        }
        await Task.WhenAll(receiver, route).WaitAsync(timeout.Token);
        if (admission.Offer(target, hostApproved: true, viewerStarted: true) is not { } replacement)
            throw new IOException("Microphone lease was not released");
        admission.Revoke(replacement);
        admission.Release(replacement);
        if (!sinkSilent || !revoked) throw new IOException("Microphone sink was not revoked on target logon change");
        if (fixturePath is not null) WriteProducerFixture(fixturePath, requests);
        Console.WriteLine("PASS pinned TLS microphone backlog discarded the stale tone and delivered the current tone");

        string library = Path.Combine(AppContext.BaseDirectory, "opus.dll");
        Console.WriteLine(FormattableString.Invariant(
            $"PASS synthetic microphone Opus + pinned TLS loopback frames={samples} codec_ms_p95={timings[(int)(samples * .95) - 1]:F3} cpu_ms={cpu:F1} payload_kbit_s={payload * 8d / (samples * 20):F1} working_set_mib={process.WorkingSet64 / 1048576d:F1} opus_bytes={new FileInfo(library).Length} tls_first_send_to_fixture_sink_ms={loopbackMs:F1}"));
    }

    private static async Task CheckAttachmentTargetChange()
    {
        var desktop = new WindowsSessionSnapshot(1, 0, true, "Default", "Default", Locked: false, ConsoleSessionId: 1);
        if (!HostMicrophoneTarget.AllowsCapture(desktop, desktop) ||
            HostMicrophoneTarget.AllowsCapture(desktop with { SessionId = uint.MaxValue }, desktop with { SessionId = uint.MaxValue }) ||
            HostMicrophoneTarget.AllowsCapture(desktop, desktop with { Locked = null }) ||
            HostMicrophoneTarget.AllowsCapture(desktop, desktop with { Locked = true }) ||
            HostMicrophoneTarget.AllowsCapture(desktop, desktop with { ConsoleSessionId = 2 }) ||
            HostMicrophoneTarget.AllowsCapture(desktop, desktop with { InputDesktop = "Winlogon", AllowSecureDesktop = true }))
            throw new IOException("The microphone target check accepted an unverified desktop");
        var admission = new MicrophoneAdmission();
        var target = new MicrophoneScope(Guid.NewGuid(), 1, "S-1-5-21-1-2-3-1001", 123);
        var offer = admission.Offer(target, hostApproved: true, viewerStarted: true)!;
        var router = new AttachmentRouter();
        using var stream = new MemoryStream();
        using var transport = new SslStream(stream);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int targetChecks = 0;
        try
        {
            await HostMicrophoneAttachment.Run(router, admission, offer,
                () => ++targetChecks == 1 ? target : target with { LogonId = 124 },
                (ticket, _) =>
                {
                    if (!router.Route(new(null, transport, new(MicrophoneAttachment.BindKind, Text: ticket))))
                        throw new IOException("Fixture microphone attachment could not be routed");
                    return Task.CompletedTask;
                },
                (_, _, _) => throw new InvalidOperationException("Microphone started after its target changed"),
                timeout.Token);
            throw new IOException("A changed microphone target was unexpectedly accepted");
        }
        catch (UnauthorizedAccessException) when (targetChecks == 2) { }
        if (admission.CanWrite(offer, target) || admission.Offer(target, true, true) is not { } replacement)
            throw new IOException("The rejected microphone attachment did not release its lease");
        MicrophoneScope? current = target;
        try
        {
            await HostMicrophoneAttachment.Run(router, admission, replacement, () => current,
                (_, _) => { current = null; return Task.CompletedTask; },
                (_, _, _) => throw new InvalidOperationException("Canceled desktop started microphone capture"),
                timeout.Token);
            throw new IOException("Pending microphone attachment survived desktop loss");
        }
        catch (UnauthorizedAccessException) when (!timeout.IsCancellationRequested) { }
        if (admission.Offer(target, true, true) is null)
            throw new IOException("Pending microphone attachment retained its lease after desktop loss");
    }

    private static void WriteProducerFixture(string path, List<byte[]> requests)
    {
        using var writer = new BinaryWriter(File.Create(path));
        foreach (byte[] request in requests)
        {
            writer.Write(request.Length);
            writer.Write(request);
        }
    }

    private static async Task CheckCaptureBoundary(string? fixturePath, bool bufferedBacklog = false)
    {
        using var stream = new OpenMicrophoneFixture();
        using var encoder = new MicrophoneOpusEncoder();
        static short[] Tone(int frequency) => Enumerable.Range(0, MicrophoneProtocol.SamplesPerFrame)
            .Select(i => (short)(16000 * Math.Sin(2 * Math.PI * frequency * i / MicrophoneProtocol.SampleRate))).ToArray();
        var oldSignal = Tone(400);
        var newSignal = Tone(800);
        for (int i = 1; i <= 2; i++)
            await MicrophoneProtocol.Write(stream, new(i, i * 200_000, encoder.Encode(oldSignal)));
        encoder.Reset();
        // Keep the entire fixture within the buffer's six-frame capacity so
        // passing requires boundary handling rather than overflow eviction.
        for (int i = 3; i <= 6; i++)
        {
            long timestamp = i * 200_000 + (bufferedBacklog ? 2_000_000 : 0);
            await MicrophoneProtocol.Write(stream, new(i, timestamp, encoder.Encode(newSignal),
                Discontinuity: !bufferedBacklog && i == 3));
        }
        stream.Position = 0;

        var oldTone = new ToneProbe(400);
        var newTone = new ToneProbe(800);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var requests = new List<byte[]>();
        using var producer = fixturePath is null ? null :
            new VirtualMicrophoneProducer(bytes => requests.Add(bytes.ToArray()), Stream.Null, 1);
        bool verified = false, cleared = false;
        await MicrophoneReceiveWorker.Run(stream, samples =>
        {
            oldTone.Append(samples);
            newTone.Append(samples);
            if (oldTone.Matches != 0) throw new IOException("Host played audio from before the capture boundary");
            producer?.Write(samples);
            if (newTone.Matches >= 2) verified = true;
        }, () => !verified, timeout.Token, () =>
        {
            producer?.Dispose();
            cleared = true;
        });
        if (!verified || !cleared) throw new IOException("Host did not play the new capture epoch and clear its sink");
        if (bufferedBacklog) Console.WriteLine("PASS microphone Opus backlog discarded the stale tone and played the current tone");
        if (fixturePath is not null) WriteProducerFixture(fixturePath, requests);
    }

    private static async Task CheckInvalidOpusFrame()
    {
        using var stream = new OpenMicrophoneFixture();
        using var encoder = new MicrophoneOpusEncoder();
        short[] pcm = Enumerable.Range(0, MicrophoneProtocol.SamplesPerFrame)
            .Select(i => (short)(16000 * Math.Sin(2 * Math.PI * 600 * i / MicrophoneProtocol.SampleRate))).ToArray();
        await MicrophoneProtocol.Write(stream, new(1, 0, [0xFF]));
        for (int i = 1; i <= 4; i++)
            await MicrophoneProtocol.Write(stream, new(i + 1, i * 200_000, encoder.Encode(pcm)));
        stream.Position = 0;
        var tone = new ToneProbe(600);
        int outputFrames = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await MicrophoneReceiveWorker.Run(stream, samples =>
        {
            if (++outputFrames == 1 && samples.ContainsAnyExcept((short)0))
                throw new IOException("A malformed Opus frame did not produce silence");
            tone.Append(samples);
        }, () => tone.Matches < 2, deadline.Token, () => { });
        if (tone.Matches < 2) throw new IOException("The Host did not recover after a malformed Opus frame");

        stream.SetLength(0);
        for (int i = 1; i <= 4; i++) await MicrophoneProtocol.Write(stream, new(i, i * 200_000, [0xFF]));
        stream.Position = 0;
        bool cleared = false;
        try
        {
            await MicrophoneReceiveWorker.Run(stream, _ => { }, () => true, deadline.Token, () => cleared = true);
        }
        catch (InvalidDataException) when (cleared) { return; }
        throw new IOException("Repeated malformed Opus frames did not close the attachment");
    }

    private static async Task CheckIdleAttachment()
    {
        using var stream = new OpenMicrophoneFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        bool cleared = false;
        try
        {
            await MicrophoneReceiveWorker.Run(stream, _ => { }, () => true, deadline.Token,
                () => cleared = true, TimeSpan.FromMilliseconds(100));
        }
        catch (TimeoutException) when (cleared && !deadline.IsCancellationRequested) { return; }
        throw new IOException("An idle microphone attachment did not close and clear its sink");
    }

    private sealed class OpenMicrophoneFixture : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken) : WaitForStop(cancellationToken);

        private static async ValueTask<int> WaitForStop(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}