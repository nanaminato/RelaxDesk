using Avalonia;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Clipboard;
using RelaxDesk.Core.Audio;
using RelaxDesk.Windows.Audio;
using Avalonia.Controls;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Transport;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Threading;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Viewer;
using RelaxDesk.Windows.Connection;

namespace RelaxDesk.Viewer.Desktop;

internal sealed class ContractAudioSink : IAudioEndpoint
{
    internal int Writes;
    public bool IsDefaultDevice() => true;
    public AudioFrame? Read() => throw new InvalidOperationException();
    public int Write(ReadOnlySpan<byte> samples)
    {
        if (!samples.IsEmpty) Interlocked.Increment(ref Writes);
        return samples.Length;
    }
    public void Flush() { }
    public void Dispose() { }
}

internal static class DesktopSessionContracts
{
    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hwnd, int message, nint key, nint flags);

    private static void VerifyCodecPlayback()
    {
        List<MediaCodec> requests = [];
        var auto = new DesktopCodecPlayback(VideoCodecPreference.Auto, requests.Add);
        long second = Stopwatch.Frequency;
        auto.Decoded(MediaCodec.Av1, 0, false);
        auto.Decoded(MediaCodec.Av1, second, false);
        auto.CheckTimeout(2 * second);
        auto.Reject(MediaCodec.Av1);
        auto.Decoded(MediaCodec.Hevc, 3 * second, false);
        auto.Decoded(MediaCodec.Hevc, 4 * second, true);
        auto.CheckTimeout(6 * second);
        if (auto.Pending || auto.Accept(MediaCodec.Av1) || !auto.Accept(MediaCodec.Hevc))
            throw new IOException("Codec timeout or late AV1 frame");
        auto.Reject(MediaCodec.Hevc);
        if (!requests.SequenceEqual([MediaCodec.Av1, MediaCodec.Hevc]) ||
            auto.Accept(MediaCodec.Hevc) || !auto.Accept(MediaCodec.H264))
            throw new IOException("Automatic codec fallback order");
        foreach (var (choice, expected) in new[] { (VideoCodecPreference.Av1, MediaCodec.Av1),
            (VideoCodecPreference.Hevc, MediaCodec.Hevc), (VideoCodecPreference.H264, MediaCodec.H264) })
        {
            var manual = new DesktopCodecPlayback(choice, requests.Add);
            if (!manual.Accept(expected)) throw new IOException("Preferred codec rejected");
            try { manual.Accept(MediaCodec.DeflateBgra); throw new IOException("Unexpected codec accepted"); }
            catch (NotSupportedException) { }
            try { manual.Reject(expected); throw new IOException("Forced codec silently replaced"); }
            catch (NotSupportedException) { }
        }
        Console.WriteLine("PASS manual codec enforcement, automatic AV1 and HEVC timeout and rejection");
    }

    private static void VerifyHdrPlayback()
    {
        // Same generated Main10 SPS and IDR header as MediaChecks.
        var pq = Convert.FromHexString("00000142010102200000030090000003000003001EA0142061365959A4932BC05A848804820000030002000003000210000001280180");
        int requests = 0;
        bool supported = true;
        DesktopHdrPlayback Create() => new(() => requests++, _ => supported);
        var hdr = Create();
        if (!hdr.Accept(true, false, true, pq)) throw new IOException("Main10 PQ rejected");
        long second = Stopwatch.Frequency;
        hdr.Decoded(0, false);
        hdr.CheckOutput(second, 0);
        hdr.Decoded(second, true);
        hdr.CheckOutput(3 * second, 0);
        if (!hdr.Active || hdr.Pending || requests != 0) throw new IOException("Premature HDR fallback");
        hdr.Decoded(3 * second, false);
        hdr.Decoded(4 * second, false);
        hdr.CheckOutput(5 * second, 0);
        hdr.Reject();
        if (requests != 1 || hdr.Active || hdr.Pending || hdr.Accept(true, false, true, pq) ||
            !hdr.Accept(false, false, true, [])) throw new IOException("HDR timeout or late frame");
        hdr = Create();
        supported = false;
        hdr.Accept(true, false, true, pq);
        hdr.CheckOutput(second, 0);
        if (requests != 2 || Create().Accept(true, true, true, pq) ||
            Create().Accept(true, false, true, pq.AsSpan(0, 24)) || requests != 4)
            throw new IOException("HDR output loss, bitmap or malformed key frame");
        Console.WriteLine("PASS HDR playback state, timeout, output loss and one-shot SDR fallback (synthetic)");
    }

    internal static async Task Run(string hostPath, Window window, NativeVideoSurface surface, bool udp, bool recovery)
    {
        VerifyCodecPlayback();
        VerifyHdrPlayback();
        if (recovery)
        {
            await RunCase(hostPath, window, surface, false, Scenario.Recover);
            return;
        }
        if (!udp)
        {
            await RunCase(hostPath, window, surface, false, Scenario.RejectFingerprint);
            await RunCase(hostPath, window, surface, false, Scenario.Deny);
            await RunCase(hostPath, window, surface, false, Scenario.Cancel);
            await RunCase(hostPath, window, surface, false, Scenario.Resolution);
            await RunCase(hostPath, window, surface, false, Scenario.Independent);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentDrop);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentStall);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentSoftware);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentHardware);
            await RunCase(hostPath, window, surface, false, Scenario.IndependentFallback);
            if (!DesktopAttempt.RequiresBitmap(["h264", MediaProtocol.HybridTextRefinement]) ||
                !DesktopAttempt.RequiresBitmap(["h264", MediaProtocol.Hevc444]) ||
                !DesktopAttempt.RequiresBitmap(["h264", "h264-444"]) ||
                DesktopAttempt.RequiresBitmap(["h264", "deflate"]))
                throw new IOException("Unexpected presentation mode for negotiated codecs");
            await RunCase(hostPath, window, surface, false, Scenario.Rgb);
            await RunCase(hostPath, window, surface, false, Scenario.Hybrid);
            await RunCase(hostPath, window, surface, false, Scenario.Bitmap);
            await RunCase(hostPath, window, surface, false, Scenario.Audio);
            await RunCase(hostPath, window, surface, false, Scenario.Pointer);
            await RunCase(hostPath, window, surface, false, Scenario.Files);
            await RunCase(hostPath, window, surface, false, Scenario.CancelFiles);
        }
        await RunCase(hostPath, window, surface, udp, Scenario.Approve);
    }

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint kind);

    internal static async Task RunCycles(string hostPath)
    {
        using var process = Process.GetCurrentProcess();
        for (int cycle = 1; cycle <= 100; cycle++)
        {
            var video = new VideoHost();
            var window = new Window { Title = $"RelaxDesk · {cycle}/100", Width = 960, Height = 600, Content = video };
            bool joined = false;
            window.Closing += (_, e) => e.Cancel = !joined;
            window.Show();
            try
            {
                await Task.Delay(100);
                await RunCase(hostPath, window, video.Surface, false, Scenario.Approve);
            }
            finally
            {
                joined = true;
                window.Content = null;
                window.Close();
            }
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var resources = Windows.Media.GraphicsDiagnostics.Resources();
            process.Refresh();
            var record = new
            {
                cycle, pid = process.Id, utc = DateTimeOffset.UtcNow, process.PrivateMemorySize64,
                process.WorkingSet64, process.HandleCount, threads = process.Threads.Count,
                gen2 = GC.CollectionCount(2), gdi = GetGuiResources(process.Handle, 0),
                user = GetGuiResources(process.Handle, 1), resources.Windows, resources.Renderers,
                resources.Decoders, resources.Frames, resources.Callbacks, resources.Empty
            };
            Console.WriteLine("cycle_result " + JsonSerializer.Serialize(record));
            if (!resources.Empty || video.Surface.Handle != 0)
                throw new IOException($"Unreleased video resources after cycle {cycle}");
        }
        // Diagnostics only, after the measured interval. Never use this sample
        // to replace a cycle count or to hide a pre-collection resource failure.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(500);
        process.Refresh();
        Console.WriteLine($"post_collection handles={process.HandleCount} private_bytes={process.PrivateMemorySize64}");
        Console.WriteLine("PASS 100 fresh connections, display switch, minimize/restore, disconnect and close cycles");
    }

    internal static async Task Soak(string hostPath, Window window, VideoHost video, int seconds)
    {
        if (seconds is < 15 or > 14400) throw new ArgumentOutOfRangeException(nameof(seconds));
        await RunCase(hostPath, window, video.Surface, false, Scenario.Approve, seconds);
        window.Content = null;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (video.Surface.Handle != 0 || !Windows.Media.GraphicsDiagnostics.Resources().Empty)
            throw new IOException("Soak retained native resources");
        Console.WriteLine($"PASS continuous desktop soak seconds={seconds} resources_empty=true");
    }

    private static async Task ObserveSoak(DesktopAttempt attempt, Task session, Process host, int seconds,
        CancellationToken token)
    {
        using var process = Process.GetCurrentProcess();
        var elapsed = Stopwatch.StartNew();
        int submitted = -1;
        while (true)
        {
            process.Refresh();
            host.Refresh();
            var resources = Windows.Media.GraphicsDiagnostics.Resources();
            var row = new
            {
                pid = process.Id, hostPid = host.Id, elapsed = elapsed.Elapsed.TotalSeconds,
                utc = DateTimeOffset.UtcNow, process.PrivateMemorySize64, process.WorkingSet64,
                process.HandleCount, threads = process.Threads.Count, cpuMs = process.TotalProcessorTime.TotalMilliseconds,
                hostPrivate = host.PrivateMemorySize64, hostCpuMs = host.TotalProcessorTime.TotalMilliseconds,
                gen2 = GC.CollectionCount(2), gdi = GetGuiResources(process.Handle, 0), user = GetGuiResources(process.Handle, 1),
                resources.Windows, resources.Renderers, resources.Decoders, resources.Frames, resources.Callbacks,
                attempt.Received, attempt.Submitted, attempt.BitmapFrames, attempt.ReadbackBytes, attempt.Busy
            };
            Console.WriteLine("soak_result " + JsonSerializer.Serialize(row));
            if (row.BitmapFrames != 0 || row.ReadbackBytes != 0 || row.Submitted <= submitted ||
                row.Windows == 0 || row.Renderers == 0 || row.Decoders == 0)
                throw new IOException("Missing hardware progress during soak");
            submitted = row.Submitted;
            if (row.elapsed >= seconds) break;
            // Avoid a near-zero last interval when the deadline is close.
            var delay = TimeSpan.FromSeconds(seconds - row.elapsed <= 12 ? seconds - row.elapsed : 10);
            if (await Task.WhenAny(session, Task.Delay(delay + TimeSpan.FromMilliseconds(2), token)) == session)
            {
                await session;
                throw new IOException("Desktop ended before soak deadline");
            }
            token.ThrowIfCancellationRequested();
        }
    }

    private sealed class MemoryClipboard : IContentClipboard
    {
        private ClipboardContentSnapshot _snapshot = new(1, null);
        public bool TryRead(ClipboardFormats formats, out ClipboardContentSnapshot snapshot)
        {
            snapshot = _snapshot;
            return true;
        }
        public bool TryWrite(ClipboardContent content, long expectedVersion, out long writtenVersion)
        {
            writtenVersion = _snapshot.Version;
            if (writtenVersion != expectedVersion) return false;
            _snapshot = new(++writtenVersion, content);
            return true;
        }
        public void Dispose() { }
    }

    private enum Scenario { RejectFingerprint, Deny, Cancel, Approve, Recover, Bitmap, Rgb, Hybrid, Audio, Files, CancelFiles, Pointer, Resolution, Independent, IndependentDrop, IndependentStall, IndependentSoftware, IndependentHardware, IndependentFallback }

    private static async Task RunCase(string hostPath, Window window, NativeVideoSurface surface, bool udp, Scenario scenario, int soakSeconds = 0)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30 + soakSeconds));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        const string user = "desktop-contract";
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var root = Directory.CreateTempSubdirectory("RelaxDesk-Loopback-");
        var start = new ProcessStartInfo(Path.GetFullPath(hostPath))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (hostPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(start.FileName);
            start.FileName = "dotnet";
        }
        string cut = Path.Combine(root.FullName, "cut-audio");
        bool pointer = scenario == Scenario.Pointer;
        bool audio = scenario == Scenario.Audio;
        bool fileRecovery = scenario is Scenario.Files or Scenario.CancelFiles;
        var sinks = new System.Collections.Concurrent.ConcurrentQueue<ContractAudioSink>();
        string? independentMode = scenario switch
        {
            Scenario.Independent or Scenario.IndependentSoftware or Scenario.IndependentHardware or Scenario.IndependentFallback => "4k",
            Scenario.IndependentDrop => "4k-recovery",
            Scenario.IndependentStall => "4k-first-frame-stall",
            _ => null
        };
        if (independentMode is not null) start.Environment["RELAXDESK_TEST_INDEPENDENT_DISPLAYS"] = independentMode;
        if (scenario == Scenario.Bitmap) start.Environment["RELAXDESK_TEST_INDEPENDENT_DISPLAYS"] = "1";
        if (scenario == Scenario.Resolution)
            start.Environment["RELAXDESK_TEST_INDEPENDENT_DISPLAYS"] = "host-resolution";
        if (audio) start.Environment["RELAXDESK_TEST_AUDIO_CUT_FILE"] = cut;
        foreach (string arg in new[] { "--shell", "--file-root", root.FullName, "127.0.0.1", port.ToString(), pointer ? "test-pointer-sync" : audio ? "test-audio" : fileRecovery ? "test-clipboard-files" : "test-displays" })
            start.ArgumentList.Add(arg);
        start.Environment["RELAXDESK_TEST_PASSWORD_VERIFIER"] = JsonSerializer.Serialize(PasswordVerifier.Create(user, password));
        using var host = Process.Start(start) ?? throw new IOException("Synthetic host failed to start");
        // Process does not own synchronous redirected streams after a caller retrieves them.
        using var hostEvents = host.StandardOutput;
        using var approvals = host.StandardInput;
        Task? drain = null;
        using var identity = new DesktopIdentity(null, udp);
        bool recover = scenario == Scenario.Recover;
        int opens = 0, tcpFrames = 0, udpFrames = 0;
        using var client = new SessionClient
        {
            DeflateOnly = scenario == Scenario.Rgb,
            OfferLosslessRgbTiles = scenario is Scenario.Rgb or Scenario.Hybrid,
            OfferHybridTextRefinement = scenario == Scenario.Hybrid,
            RequestClipboardRecovery = scenario == Scenario.Bitmap,
            RequestClipboardTextWrite = scenario == Scenario.Bitmap,
            RequestTextInjectionPolicy = scenario == Scenario.Approve && soakSeconds == 0,
            RequestPointerSync = udp || pointer || independentMode is not null,
            RequestPointerCompression = pointer,
            RequestEncoderStatus = soakSeconds == 0,
            RequestVideoPause = true,
            RequestVideoScaling = udp || independentMode is not null,
            RequestedInitialVideoSettings = udp || independentMode is not null ? new(30, 8_000_000, 1) : null,
            Network = recover ? NetworkMode.Auto : udp ? NetworkMode.Udp : NetworkMode.Tcp,
            RequestFileRecovery = fileRecovery,
            RequestAudioRecovery = audio,
            RequestQuicRecovery = recover,
            OfferMicrophone = true,
            RequestControlFallback = true,
            RequestQuicControl = udp || recover,
            RequestQuicFile = udp,
            RequestQuicAttachments = udp,
            ConnectQuic = udp || recover ? (endpoint, certificate) =>
            {
                if (recover && Interlocked.Increment(ref opens) == 1)
                    throw new IOException("Synthetic initial UDP interruption");
                return WindowsQuicDatagrams.Connect(endpoint, certificate);
            } : null,
            OpenDeviceKey = identity.Open };
        var thumbnails = Channel.CreateUnbounded<Windows.Media.BitmapThumbnail>();
        var cursors = new List<RemoteCursorMode>();
        int keyframes = 0;
        var textResults = Channel.CreateUnbounded<(long Sequence, string Status)>();
        var displayed = Channel.CreateUnbounded<DisplaySessionInfo>();
        var pauses = Channel.CreateUnbounded<Core.Protocol.Packet>();
        async Task VerifyPause(bool paused, string? id = null, long generation = 0)
        {
            var ack = await pauses.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), token);
            if (ack != VideoPauseProtocol.Response(VideoPauseProtocol.Change(ack.Sequence, paused, id, generation)))
                throw new IOException("Video pause acknowledgement targeted the wrong stream");
        }
        using var attempt = new DesktopAttempt(client, surface, action => Dispatcher.UIThread.Post(action),
            state => displayed.Writer.TryWrite(state!), syncClipboard: scenario == Scenario.Bitmap)
        {
            PauseAcknowledgedForVerification = packet => pauses.Writer.TryWrite(packet),
            ClipboardForVerification = () => new MemoryClipboard(),
            TextStatus = (sequence, status) => textResults.Writer.TryWrite((sequence, status)),
            CursorForVerification = pointer ? mode =>
            {
                if ((mode == RemoteCursorMode.Shape) != (surface.ActiveCursorHandleForTest != 0))
                    throw new IOException("Inconsistent native cursor ownership");
                cursors.Add(mode);
            } : null,
            AudioSinkForVerification = () =>
            {
                var sink = new ContractAudioSink();
                sinks.Enqueue(sink);
                return sink;
            },
            FrameForVerification = scenario != Scenario.Approve || soakSeconds > 0 ? null : (_, frame, _, _, _) =>
            {
                if (frame.KeyFrame) Interlocked.Increment(ref keyframes);
            },
            RecommendationGop = udp ? 120 : null,
            BitmapDisplay = scenario == Scenario.IndependentHardware,
            SoftwareOnly = scenario is Scenario.Bitmap or Scenario.IndependentSoftware,
            BeforeDisplayDecodeForVerification = scenario != Scenario.IndependentFallback ? null : (id, path) =>
            {
                if (path == DisplayDecodePath.Gpu || id == "test-left" && path == DisplayDecodePath.HardwareBitmap)
                    throw new System.Runtime.InteropServices.ExternalException("Synthetic display decode failure");
            },
            AutomaticThumbnail = scenario == Scenario.Bitmap,
            ThumbnailReceived = scenario == Scenario.Bitmap ? frame => thumbnails.Writer.TryWrite(frame) : null,
            AutomaticCeiling = client.RequestedInitialVideoSettings,
            SubmissionForVerification = !recover ? null : path =>
            {
                if (path == SessionPath.DirectTcp) Interlocked.Increment(ref tcpFrames);
                if (path == SessionPath.DirectQuic) Interlocked.Increment(ref udpFrames);
            }
        };
        using var cancel = token.Register(attempt.Stop);
        var windows = new DisplayWindows(window, attempt, interactive: false);
        windows.TrackVisibility();
        Task? running = null;
        try
        {
            string expected = (await Event("listening")).GetProperty("serverFingerprint").GetString()!;
            int confirmations = 0;
            using var login = CancellationTokenSource.CreateLinkedTokenSource(token);
            var connect = client.ConnectWithPassword("127.0.0.1", port, "", user, password,
                (pin, _) => Task.FromResult(++confirmations == 1 && pin == expected && scenario != Scenario.RejectFingerprint), login.Token,
                confirmTakeover: _ => throw new IOException("Unexpected existing Viewer"),
                confirmRdpTakeover: _ => throw new IOException("Unexpected RDP takeover"));
            if (scenario == Scenario.RejectFingerprint)
            {
                try { await connect; }
                catch (System.Security.Authentication.AuthenticationException error)
                    when (confirmations == 1 && error.Message == "Server certificate was not confirmed")
                {
                    VerifyBlocked();
                    return;
                }
                throw new IOException("Unconfirmed fingerprint accepted");
            }
            var request = Event("approval-request");
            if (await Task.WhenAny(request, connect) == connect)
            {
                await connect;
                throw new IOException("Skipped approval");
            }
            var approval = await request;
            if (confirmations != 1 || string.IsNullOrEmpty(approval.GetProperty("deviceFingerprint").GetString()))
                throw new IOException("Device proof or fingerprint confirmation missing");
            if (scenario == Scenario.Cancel)
            {
                login.Cancel();
                try { await connect; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    VerifyBlocked();
                    return;
                }
                throw new IOException("Canceled login completed");
            }
            await approvals.WriteLineAsync((scenario == Scenario.Deny ? "DENY " : "APPROVE ") + approval.GetProperty("sessionId").GetString());
            await approvals.FlushAsync(token);
            if (scenario == Scenario.Deny)
            {
                try { await connect; }
                catch (HostConsentRejectedException)
                {
                    VerifyBlocked();
                    return;
                }
                throw new IOException("Host denial ignored");
            }
            await connect;
            Console.WriteLine($"transport={client.Video.TransportName} paths={client.ReadSessionPaths()} file={client.FilePath}");
            if (udp && (client.Video.TransportName != "UDP" || !client.FileUsesQuic ||
                client.FilePath != SessionPath.DirectQuic))
                throw new IOException("Expected both UDP video and a reliable QUIC file stream");
            int accepted = 0, routed = 0;
            // Only scripted keyboard messages belong to the acknowledgement
            // sequence. Resizing HWNDs can generate unsolicited WM_MOUSEMOVE.
            bool injecting = false;
            surface.RichInput = input =>
            {
                if (!injecting || input.Kind != "key") return;
                routed++;
                if (attempt.TryInput(input)) accepted++;
            };
            void SendTestKeys()
            {
                int beforeKeys = accepted, beforeRouted = routed;
                injecting = true;
                try
                {
                    SendMessageW(surface.Handle, 0x100, 65, 0x1e0001);
                    SendMessageW(surface.Handle, 0x101, 65, unchecked((int)0xc01e0001));
                }
                finally { injecting = false; }
                if (accepted - beforeKeys != 2) throw new IOException($"Expected one key down and one key up, foreground={GetForegroundWindow() == window.TryGetPlatformHandle()?.Handle} listener={surface.RichInput != null} active={window.IsActive} focus={surface.OwnsKeyboard} ready={attempt.InputReady} routed={routed - beforeRouted} accepted={accepted - beforeKeys}");
            }
            surface.RenderInvalidated = attempt.Redraw;
            running = attempt.Run();
            if (scenario is Scenario.Rgb or Scenario.Hybrid)
            {
                while (attempt.Submitted < 3 || !attempt.InputReady)
                {
                    if (running.IsCompleted) throw new IOException("Picture mode session ended", running.Exception);
                    await Task.Delay(25, token);
                }
                var path = attempt.VideoPath.Read() ?? throw new IOException("Missing picture mode diagnostics");
                bool bitmap = DesktopAttempt.RequiresBitmap(client.Capabilities);
                if (bitmap != (attempt.BitmapFrames > 0) || scenario == Scenario.Rgb &&
                    (!client.SupportsLosslessRgbTiles || !bitmap || path.Frame.Codec is not
                        (MediaCodec.DeflateBgra or MediaCodec.DeflateBgraTiles or MediaCodec.DeflateBgraDelta)))
                    throw new IOException("Negotiated picture mode does not match presentation");
                bool expectedFallback = scenario == Scenario.Hybrid && !client.Capabilities.Contains(MediaProtocol.HybridTextRefinement);
                if ((path.Frame.Fallback == "Desktop.HybridFallback") != expectedFallback ||
                    expectedFallback && !path.Format().Contains(Core.Localization.Strings.Get("Desktop.HybridFallback")))
                    throw new IOException("Incorrect hybrid fallback diagnostics");
                Console.WriteLine($"PASS {scenario} request, hybrid={client.Capabilities.Contains(MediaProtocol.HybridTextRefinement)} presented={path.Frame.Codec} bitmap={bitmap}");
                await attempt.Disconnect();
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }
            if (pointer)
            {
                while (cursors.Count < 10 || attempt.Submitted < 1)
                {
                    if (running.IsCompleted) throw new IOException("Pointer session ended", running.Exception);
                    await Task.Delay(25, token);
                }
                if (attempt.Received != 1 || attempt.Submitted != 1 ||
                    !cursors.SequenceEqual(Enumerable.Repeat(RemoteCursorMode.Shape, 7)
                        .Concat([RemoteCursorMode.Hidden, RemoteCursorMode.Shape, RemoteCursorMode.Default])))
                    throw new IOException($"Unexpected cursor transitions {string.Join(',', cursors)} frames={attempt.Received}");
                await attempt.Disconnect();
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Console.WriteLine("PASS ten native cursor transitions, hidden and default fallback on one static video frame");
                return;
            }
            if (fileRecovery)
            {
                if (!client.SupportsFileRecovery || client.Data is not { } original)
                    throw new IOException("Missing file recovery negotiation");
                var control = client.Control;
                var video = client.Video;
                var folder = Directory.CreateTempSubdirectory("RelaxDesk-Resume-");
                try
                {
                    while (attempt.Files?.Enabled != true || attempt.Submitted == 0) await Task.Delay(20, token);
                    var files = attempt.Files;
                    // The synthetic Host deliberately changes its clipboard on its third poll.
                    // Wait for that notification before taking the upload's version snapshot.
                    while (await files.ClipboardVersionForVerification(token) < 2) await Task.Delay(25, token);
                    var queue = files.QueueForVerification!;
                    var payload = RandomNumberGenerator.GetBytes(2 * 1024 * 1024);
                    await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "resume.bin"), payload, token);
                    var upload = files.Send([folder.FullName]);
                    while (files.Status.CompletedBytes < 128 * 1024)
                    {
                        if (upload.IsCompleted) throw new IOException("Upload ended before cut", upload.Exception);
                        await Task.Delay(20, token);
                    }
                    var id = queue.Snapshot().Single(job => job.TotalBytes == payload.Length).Id;
                    int before = attempt.Submitted;
                    original.Dispose();
                    if (scenario == Scenario.CancelFiles)
                    {
                        files.Cancel();
                        try { await upload.WaitAsync(token); throw new IOException("Cancelled upload completed"); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                        while (files.QueueForVerification is not { } fresh || ReferenceEquals(queue, fresh))
                            await Task.Delay(25, token);
                        if (files.Status.Pending != 0 || Directory.EnumerateFiles(root.FullName, "resume.bin", SearchOption.AllDirectories).Any())
                            throw new IOException("Cancelled upload was replayed");
                        if (Directory.EnumerateFiles(root.FullName, "*.partial", SearchOption.AllDirectories).Any())
                            throw new IOException("Cancelled upload checkpoint retained");
                        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "next.txt"), "next", token);
                        await files.Send([Path.Combine(folder.FullName, "next.txt")]).WaitAsync(token);
                        Console.WriteLine("PASS cancelled interrupted upload not replayed, next selection succeeded");
                    }
                    else
                    {
                        await upload.WaitAsync(token);
                        var resumed = files.QueueForVerification!.Snapshot().Single(job => job.Id == id);
                        var received = Directory.EnumerateFiles(root.FullName, "resume.bin", SearchOption.AllDirectories).Single();
                        if (resumed.ResumedFrom <= 0 || resumed.ResumedFrom >= payload.Length ||
                            !SHA256.HashData(await File.ReadAllBytesAsync(received, token)).SequenceEqual(SHA256.HashData(payload)) ||
                            ReferenceEquals(original, client.Data) || !ReferenceEquals(control, client.Control) ||
                            !ReferenceEquals(video, client.Video) || attempt.Submitted <= before)
                            throw new IOException("File recovery did not preserve content or session");
                        Console.WriteLine($"PASS upload resumed at {resumed.ResumedFrom}, same job, video and control, SHA256 matched");
                    }
                }
                finally { folder.Delete(true); }
                await attempt.Disconnect();
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }
            async Task VerifyStatistics()
            {
                var dialog = new StatisticsWindow(window, Core.Presentation.AppearancePalette.For(Core.Presentation.AppearanceTheme.Light),
                    client, attempt, new(), "127.0.0.1", DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"), Path.Combine(root.FullName, "stats.log"));
                dialog.Show(window);
                try
                {
                    while (dialog.Updates < 2) await Task.Delay(25, token);
                    if (dialog.Sample is not { PresentedVideo: { Sequence: > 0, Generation: > 0, Encoder.FrameRateLimit: > 0,
                            CaptureSize: { Width: > 0, Height: > 0 } }, PresentationSize: { Width: > 0, Height: > 0 } })
                        throw new IOException($"Missing presented video information: {dialog.Sample?.PresentedVideo} / {dialog.Sample?.PresentationSize}");
                    if (dialog.Sample is not { Pipeline.Frames: > 0 } sample || dialog.FullReport is not { } report ||
                        (audio && !report.Contains(client.SystemAudioOpusBitrate == 0 ? "PCM" : "Opus")) ||
                        (udp && sample.Network is null) || dialog.ShareReport?.Contains("127.0.0.1") != false)
                        throw new IOException("Missing live transport statistics or private endpoint exposed");
                }
                finally { dialog.Close(); }
                Console.WriteLine($"PASS live statistics with audio={audio} udp={udp}");
            }
            if (audio)
            {
                if (!client.SupportsAudioRecovery) throw new IOException("Audio recovery unavailable");
                while (!sinks.TryPeek(out var initial) || Volatile.Read(ref initial.Writes) == 0 || attempt.Submitted == 0)
                    await Task.Delay(25, token);
                await VerifyStatistics();
                int before = attempt.Submitted;
                attempt.SetVolume(.5, true);
                await File.WriteAllTextAsync(cut, "", token);
                while (sinks.Count < 2 || attempt.Submitted <= before) await Task.Delay(25, token);
                var replacement = sinks.Last();
                await Task.Delay(350, token);
                if (Volatile.Read(ref replacement.Writes) != 0) throw new IOException("Audio recovery lost mute");
                attempt.SetVolume(.5, false);
                while (Volatile.Read(ref replacement.Writes) == 0 || attempt.Submitted <= before)
                    await Task.Delay(25, token);
                await attempt.Disconnect();
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Console.WriteLine("PASS system audio reattached muted, resumed after unmute and video advanced");
                return;
            }
            var first = await WaitDisplay();
            if (independentMode is not null)
            {
                if (!attempt.IsIndependentLayout(first)) throw new IOException("Missing oversized display topology");
                windows.Open(first);
                while (windows.Presented != 2)
                {
                    if (windows.LastStreamError is { } failure) throw new IOException("Independent display failed", failure);
                    if (windows.Count != 2) throw new IOException("Lost independent display");
                    await Task.Delay(30, token);
                }
                var independent = windows.SaveLayout();
                if (independent.Count != 2) throw new IOException("Missing independent display bounds");
                async Task VerifyTarget(int index)
                {
                    string? line;
                    do { line = await hostEvents.ReadLineAsync(token); }
                    while (line != null && !line.StartsWith("test_independent_display_input ", StringComparison.Ordinal));
                    if (line?.Split(' ').ElementAtOrDefault(1) != "display=" + independent.Keys.ElementAt(index))
                        throw new IOException($"Expected {independent.Keys.ElementAt(index)}, received {line ?? "EOF"}");
                }
                if (scenario == Scenario.IndependentDrop)
                {
                    int leftIndex = Array.IndexOf(independent.Keys.ToArray(), "test-left");
                    var retired = windows.IndependentInput(leftIndex)!;
                    var sibling = windows.IndependentInput(1 - leftIndex)!;
                    while (windows.Presented != 2 || windows.IndependentInput(leftIndex) == retired)
                    {
                        if (windows.LastStreamError is { } error) throw new IOException("Display recovery failed", error);
                        if (windows.IndependentInput(1 - leftIndex) != sibling)
                            throw new IOException("Independent stream failure disturbed its sibling");
                        await Task.Delay(20, token);
                    }
                    if (retired(new("move", X: 5, Y: 7))) throw new IOException("Stale display input survived reconnect");
                }
                if (scenario == Scenario.IndependentHardware &&
                    (windows.PresentedOn(DisplayDecodePath.HardwareBitmap) != 2 || attempt.BitmapFrames == 0))
                    throw new IOException("Bitmap presentation disabled hardware decoding");
                if (scenario == Scenario.IndependentSoftware && windows.PresentedOn(DisplayDecodePath.SoftwareBitmap) != 2)
                    throw new IOException("Independent streams ignored software decode preference");
                if (scenario == Scenario.IndependentFallback && (windows.PresentedOn(DisplayDecodePath.HardwareBitmap) != 1 ||
                    windows.PresentedOn(DisplayDecodePath.SoftwareBitmap) != 1))
                    throw new IOException("Independent bitmap fallback leaked across displays");
                if (windows.RecoveryAttempts != (scenario is Scenario.IndependentDrop or Scenario.IndependentStall ? 1 : 0))
                    throw new IOException("Unexpected number of independent display recoveries");
                if (scenario == Scenario.Independent)
                {
                    var child = windows.DisplayWindow(0);
                    child.WindowState = WindowState.Minimized;
                    await VerifyPause(true, independent.Keys.First(), first.Generation);
                    if (windows.IndependentInput(0)!(new("move", X: 100, Y: 100)))
                        throw new IOException("Minimized display still accepted input");
                    var cleanup = attempt.PreparePointerModifiers(false, windows.IndependentInput(1), key => key == 0xA3);
                    if (cleanup is null) throw new IOException("Right Ctrl was not synchronized on sibling");
                    await VerifyTarget(1);
                    cleanup();
                    await VerifyTarget(1);
                    Console.WriteLine("PASS minimized display rejects input while sibling receives temporary right Ctrl pair");
                    child.WindowState = WindowState.Normal;
                    await VerifyPause(false, independent.Keys.First(), first.Generation);
                    Console.WriteLine("PASS independent minimize and restore acknowledged by display ID");
                    var oldBindings = Enumerable.Range(0, 2).Select(windows.IndependentInput).ToArray();
                    var low = DesktopVideoOptions.Select(RelaxDesk.Windows.Connection.ViewerPreferences.OfficeDefaults, 2);
                    if (!attempt.RequestQuality(DesktopVideoOptions.Settings(low), false))
                        throw new IOException("Independent display quality request failed");
                    while (!attempt.QualityReady || windows.Presented != 2 ||
                        Enumerable.Range(0, 2).Any(i => oldBindings[i] == windows.IndependentInput(i)))
                    {
                        if (windows.LastStreamError is { } failure) throw new IOException("Independent rebind failed", failure);
                        if (windows.Count != 2) throw new IOException("Independent display lost during quality change");
                        await Task.Delay(25, token);
                    }
                    if (attempt.CurrentMaximumHeight != 720 || windows.RecoveryAttempts != 0 ||
                        oldBindings.Any(sendOld => sendOld!(new("move", X: 1, Y: 2))))
                        throw new IOException("Independent display quality generation mismatch");
                    Console.WriteLine("PASS two independent streams rebound at 720p, previous input bindings rejected");
                }
                var send = windows.IndependentInput(0)!;
                for (int index = 0; index < 2; index++)
                {
                    if (!windows.IndependentInput(index)!(new("move", X: 123, Y: 321)))
                        throw new IOException("Independent input rejected");
                    await VerifyTarget(index);
                }
                windows.CloseAll();
                if (send(new("move", X: 0, Y: 0))) throw new IOException("Retired display retained input");
                while (windows.Count > 0) await Task.Delay(20, token);
                await attempt.Disconnect();
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Console.WriteLine($"PASS {scenario} two independent display attachments, presentation, targeted input and teardown");
                return;
            }
            if (udp && scenario == Scenario.Approve && soakSeconds == 0) await VerifyStatistics();
            if (scenario == Scenario.Resolution)
            {
                var small = new DesktopSize(512, 320);
                var original = new DesktopSize(640, 360);
                if (first.Resolution is null || attempt.ChangeResolution(first.Generation - 1, small) ||
                    attempt.ChangeResolution(first.Generation, new(3840, 2160)) ||
                    !attempt.ChangeResolution(first.Generation, small) || attempt.ChangeResolution(first.Generation, small))
                    throw new IOException("Resolution offer or authorization mismatch");
                var changed = await WaitDisplay();
                if (changed.Generation != first.Generation + 1 || changed.Resolution?.Original != original ||
                    HostResolutionMenu.Target(changed)?.Bounds is not { Width: 512, Height: 320 })
                    throw new IOException("Missing resized display or restoration menu");
                await Task.Delay(1100, token);
                if (!attempt.ChangeResolution(changed.Generation, original))
                    throw new IOException("Restore rejected");
                var restored = await WaitDisplay();
                if (restored.Generation != changed.Generation + 1 || restored.Resolution?.Original is not null ||
                    HostResolutionMenu.Target(restored)?.Bounds is not { Width: 640, Height: 360 })
                    throw new IOException("Original resolution was not presented");
                if (GetForegroundWindow() != window.TryGetPlatformHandle()?.Handle)
                {
                    window.WindowState = WindowState.Minimized;
                    await VerifyPause(true);
                    window.WindowState = WindowState.Normal;
                    await VerifyPause(false);
                    while (!attempt.InputReady) await Task.Delay(20, token);
                }
                window.Activate();
                await Task.Delay(100, token);
                surface.FocusInput();
                SendTestKeys();
                await VerifyInput(restored.Generation);
                await attempt.Disconnect();
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Console.WriteLine("PASS synthetic host resolution, stale and unoffered rejection, restore and fresh input");
                return;
            }
            if (scenario == Scenario.Bitmap)
            {
                if (!attempt.CanWriteClipboardText ||
                    await attempt.WriteClipboardText("Clipboard \u4e2d\u6587") != ClipboardWriteResult.Written)
                    throw new IOException("Synthetic clipboard write was not acknowledged");
                Console.WriteLine("PASS isolated remote clipboard text write");
                if (!client.SupportsClipboardRecovery || client.ClipboardData is not { } clipboard)
                    throw new IOException("Clipboard recovery unavailable");
                int before = attempt.Submitted;
                await clipboard.ShutdownAsync();
                while (attempt.ClipboardReattachments == 0 || !attempt.CanWriteClipboardText || attempt.Submitted <= before)
                {
                    if (running.IsCompleted) throw new IOException("Clipboard interruption ended session");
                    if (!attempt.ClipboardActive) throw new IOException("Clipboard interruption ended sync");
                    await Task.Delay(25, token);
                }
                if (await attempt.WriteClipboardText("After recovery") != ClipboardWriteResult.Written)
                    throw new IOException("Reattached clipboard write was not acknowledged");
                Console.WriteLine("PASS clipboard reattached, fresh write acknowledged and video advanced on same session");
                var automatic = await thumbnails.Reader.ReadAsync(token);
                if (automatic.Width > 480 || automatic.Height > 270 || attempt.BitmapFrames == 0 ||
                    attempt.ReadbackBytes != 0) throw new IOException("Missing software-only preview");
                await Task.Delay(200, token);
                if (thumbnails.Reader.TryPeek(out _) || !attempt.RequestThumbnail())
                    throw new IOException("Expected one automatic preview and an enabled manual action");
                var manual = await thumbnails.Reader.ReadAsync(token);
                if (ReferenceEquals(automatic.Pixels, manual.Pixels)) throw new IOException("Reused preview pixels");
                attempt.SetDesktopPaused(true);
                if (attempt.RequestThumbnail()) throw new IOException("Captured paused desktop");
                await attempt.Disconnect();
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Console.WriteLine("PASS software display, one automatic and one manual preview, pause denied");
                return;
            }
            if (recover)
            {
                if (!client.SupportsQuicRecovery) throw new IOException("No recovery negotiated");
                while (Volatile.Read(ref udpFrames) < 5)
                {
                    if (running.IsCompleted) { await running; throw new IOException("Recovery ended early"); }
                    await Task.Delay(50, token);
                }
                if (opens < 2 || tcpFrames == 0) throw new IOException("Missing TCP fallback submissions");
                Console.WriteLine($"PASS synthetic UDP startup interruption, presented TCP={tcpFrames} recovered UDP={udpFrames}");
            }
            if (scenario == Scenario.Approve && !udp && soakSeconds == 0)
            {
                int beforeRefresh = Volatile.Read(ref keyframes);
                var bitrate = attempt.CurrentBitrate;
                if (!attempt.RefreshScreen() || attempt.RefreshScreen()) throw new IOException("Refresh throttling failed");
                while (Volatile.Read(ref keyframes) == beforeRefresh) await Task.Delay(25, token);
                if (attempt.CurrentBitrate != bitrate || !attempt.InputReady) throw new IOException("Refresh changed quality or input");
                Console.WriteLine("PASS manual refresh, key frame submission and one-second throttle");
                attempt.RouteProbe.Notify();
                if (!attempt.RouteProbe.ChangePending) throw new IOException("Missing network change");
                using var routeLimit = CancellationTokenSource.CreateLinkedTokenSource(token);
                routeLimit.CancelAfter(TimeSpan.FromSeconds(6));
                while (attempt.RouteProbe.ChangePending) await Task.Delay(25, routeLimit.Token);
                if (!attempt.InputReady || running.IsCompleted) throw new IOException("Unexpected reconnect after route acknowledgement");
                Console.WriteLine("PASS network change probe acknowledged on original session");
            }
            // test-displays never allows capture. Exercise only the status command.
            if (attempt.CanCapture || !attempt.CanQueryMicrophone) throw new IOException("Unexpected microphone grant");
            var status = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool registered = false;
            attempt.ToggleMicrophone(() =>
            {
                if (attempt.Microphone.Lifetime is null) status.TrySetResult();
            }, () => registered = true, () => { });
            await status.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (registered || attempt.Microphone.Capture is not null || attempt.Microphone.Status != "Microphone.Unsupported")
                throw new IOException("Unexpected status-only microphone result");
            Console.WriteLine("PASS unavailable microphone query without capture");
            if (first.Selected != "all") throw new IOException("Synthetic fixture requires an all-display canvas");
            var area = new PixelRect(-1920, -120, 1920, 1040);
            var cascade = Enumerable.Range(0, 3).Select(i =>
                DisplayWindows.InitialLayout(new(-1850, -80), area, 1.5, i, 3)).ToArray();
            if (cascade[0].Position != new PixelPoint(-1796, -26) ||
                cascade[2].Position != new PixelPoint(-1688, 82) || cascade[0].Size != new Size(624, 441))
                throw new IOException("Mixed DPI display cascade changed");
            var compact = DisplayWindows.InitialLayout(new(3000, 2000), new(-800, 0, 800, 600), 2, 2, 3);
            if (compact.Position != new PixelPoint(-800, 0) || compact.Size != new Size(384, 261))
                throw new IOException("Display window escaped compact work area");
            var ownerActive = window.IsActive;
            windows.Open(first);
            if (windows.Count != 3) throw new IOException("Missing shared display windows");
            while (windows.Presented != 3) await Task.Delay(20, token);
            if (ownerActive && !window.IsActive) throw new IOException("Display windows stole keyboard focus");
            Console.WriteLine("PASS display cascade at 150% and compact 200% with negative origins");
            var layout = windows.SaveLayout();
            var targets = Enumerable.Range(0, 3).Select(windows.Target).ToArray();
            var handles = targets.Select(target => target.Hwnd).ToArray();
            var left = targets.Single(target => target.Region.DisplayBounds.X < 0);
            var topLeft = left.Region.MapNormalizedInput(0, 0);
            var bottomRight = left.Region.MapNormalizedInput(65535, 65535);
            if (topLeft != (0, 0) || bottomRight.X >= 32768 || bottomRight.Y >= 65535 ||
                !attempt.TryWindowInput(left, new("move", X: 65535, Y: 65535)))
                throw new IOException("Negative-coordinate projection failed");
            await VerifyInput(first.Generation, 1);
            if (handles.Any(hwnd => hwnd == 0) || handles.Distinct().Count() != 3)
                throw new IOException("Unexpected display HWND");
            windows.CloseAll();
            if (attempt.TryWindowInput(left, new("key", VirtualKey: 65)))
                throw new IOException("Closing display accepted input");
            while (windows.Count > 0) await Task.Delay(20, token);
            // Avalonia defers native-control disposal after the visual is detached.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (handles.Any(IsWindow)) throw new IOException($"Retired HWND is still alive, windows={Windows.Media.GraphicsDiagnostics.Resources().Windows}");
            layout.Remove(left.Region.DisplayId);
            windows.Open(first, layout);
            if (windows.Count != 2) throw new IOException("Reopened a closed display");
            while (windows.Presented != 2) await Task.Delay(20, token);
            var restoredLayout = windows.SaveLayout();
            if (layout.Any(pair => !restoredLayout.TryGetValue(pair.Key, out var bounds) ||
                bounds.State != pair.Value.State || Math.Abs(bounds.Position.X - pair.Value.Position.X) > 1 ||
                Math.Abs(bounds.Position.Y - pair.Value.Position.Y) > 1 || Math.Abs(bounds.Size.Width - pair.Value.Size.Width) > 1 ||
                Math.Abs(bounds.Size.Height - pair.Value.Size.Height) > 1))
                throw new IOException("Display restore lost monitor identity or dimensions");
            window.WindowState = WindowState.Minimized;
            await Task.Delay(150, token);
            if (pauses.Reader.TryPeek(out _)) throw new IOException("Shared video paused with visible crops");
            windows.DisplayWindow(0).WindowState = WindowState.Minimized;
            await Task.Delay(100, token);
            if (pauses.Reader.TryPeek(out _)) throw new IOException("Shared video paused before last crop minimized");
            windows.DisplayWindow(1).WindowState = WindowState.Minimized;
            await VerifyPause(true);
            windows.DisplayWindow(0).WindowState = WindowState.Normal;
            await VerifyPause(false);
            window.WindowState = WindowState.Normal;
            while (!attempt.InputReady) await Task.Delay(20, token);
            Console.WriteLine("PASS shared canvas pause follows the last visible crop, restore resumes once");
            windows.CloseAll();
            while (windows.Count > 0) await Task.Delay(20, token);
            Console.WriteLine("PASS shared display layout restore by identity without reopening closed display");
            Console.WriteLine($"PASS three shared display crops and worker retirement bitmap={attempt.BitmapFrames > 0}");
            window.Activate();
            await Task.Delay(100, token);
            window.WindowState = WindowState.Minimized;
            await VerifyPause(true);
            if (attempt.RefreshScreen()) throw new IOException("Hidden refresh accepted");
            int hidden = attempt.Submitted;
            await Task.Delay(150, token);
            if (attempt.Submitted != hidden || attempt.TryInput(new("key", VirtualKey: 65)))
                throw new IOException("Hidden target advanced presentation or accepted input");
            window.WindowState = WindowState.Normal;
            await VerifyPause(false);
            window.Activate();
            while (!attempt.InputReady) await Task.Delay(20, token);
            Console.WriteLine("PASS Host video pause and resume acknowledgements, hidden presentation and input gate, restore");
            if (udp)
            {
                attempt.SetDesktopPaused(true);
                int frozen = attempt.Submitted;
                attempt.Redraw();
                await Task.Delay(100, token);
                if (attempt.InputReady || attempt.Submitted != frozen) throw new IOException("Paused desktop advanced");
                attempt.SetDesktopPaused(false);
                attempt.Redraw();
                while (!attempt.InputReady) await Task.Delay(20, token);
                if (attempt.Submitted <= frozen) throw new IOException("Stale frame unlocked input");
                Console.WriteLine("PASS simulated desktop pause, fresh presentation before input");
            }
            if (scenario == Scenario.Approve && soakSeconds == 0)
            {
                if (!attempt.TextModes || !client.SupportsTextInjectionResults || attempt.CanWriteClipboardText ||
                    attempt.SendText("", TextInjectionProtocol.ModeAuto) != 0 || attempt.SendText("x", "unsupported") != 0)
                    throw new IOException("Text policy negotiation or validation failed");
                foreach (string mode in new[] { TextInjectionProtocol.ModeAuto, TextInjectionProtocol.ModeScancodePreferred,
                    TextInjectionProtocol.ModeUnicode })
                {
                    long sequence = attempt.SendText("\u4e2d\u6587\n\t\U0001F642", mode);
                    if (sequence <= 0) throw new IOException("Committed text rejected");
                    var response = await textResults.Reader.ReadAsync(token);
                    if (response != (sequence, TextInjectionProtocol.StatusUnknown))
                        throw new IOException("Missing or incorrect synthetic text acknowledgement");
                    await VerifyInput(first.Generation, 1);
                }
                Console.WriteLine("PASS negotiated text modes, matching remote status and clipboard opt-out");
                attempt.SetViewport(new(400, 1, 1));
                while (!attempt.InputReady) await Task.Delay(15, token);
                var (width, height) = NativeVideoSurface.ClientSize(surface.Handle);
                if (!surface.TryPosition(width - 1, height - 1, width, height, false, out int x, out int y) ||
                    x != 65535 || y != 65535)
                    throw new IOException("Native input did not follow panned video");
                attempt.SetViewport(new());
                while (!attempt.InputReady) await Task.Delay(15, token);
                if (!surface.TryPosition(width / 2, height / 2, width, height, false, out x, out y) ||
                    Math.Abs(x - 32768) > 256 || Math.Abs(y - 32768) > 256)
                    throw new IOException("Native input did not return to fit");
                Console.WriteLine("PASS native input map after zoom, bottom-right pan and fit redraw");
            }
            var target = first.Allowed.First(id => id != first.Selected);
            surface.FocusInput();
            SendTestKeys();
            Console.WriteLine($"ready generation={first.Generation} focus={surface.OwnsKeyboard} routed={routed} queued={accepted}");
            await VerifyInput(first.Generation);
            if (attempt.Select(target, first.Generation - 1) || !attempt.Select(target, first.Generation))
                throw new IOException("Display generation guard failed");
            var screens = new DisplaySelection(null);
            screens.Requested(first, target);
            if (attempt.TryInput(new("key", VirtualKey: 65))) throw new IOException("Input accepted during display switch");
            var next = await WaitDisplay();
            if (next.Selected != target || next.Generation != first.Generation + 1)
                throw new IOException("Display switch was not presented");
            string? remembered = null;
            screens.Presented(next, value => remembered = value);
            if (remembered is null || !attempt.Select("all", next.Generation))
                throw new IOException("Could not return to all displays");
            var all = await WaitDisplay();
            var restore = new DisplaySelection(remembered).Presented(all, _ => throw new IOException());
            if (all.Selected != "all" || restore != target || !attempt.Select(restore, all.Generation))
                throw new IOException("Presented display cannot be restored");
            next = await WaitDisplay();
            if (next.Selected != target || next.Generation != all.Generation + 1)
                throw new IOException("Restored display was not presented");
            Console.WriteLine("PASS presented display identity and stale switch rejection");
            SendTestKeys();
            await VerifyInput(next.Generation);
            if (!attempt.SendShortcut(RemoteShortcut.SwitchWindow)) throw new IOException("Shortcut rejected");
            await VerifyInput(next.Generation, 4);
            var channel = attempt.Files ?? throw new IOException("No authorized file channel");
            var selection = Directory.CreateTempSubdirectory("RelaxDesk-Upload-");
            try
            {
                byte[] sample = RandomNumberGenerator.GetBytes(8192);
                await File.WriteAllBytesAsync(Path.Combine(selection.FullName, "demo.bin"), sample, token);
                await channel.Send([selection.FullName]);
                string copy = Directory.EnumerateFiles(root.FullName, "demo.bin", SearchOption.AllDirectories).Single();
                if (!(await File.ReadAllBytesAsync(copy, token)).SequenceEqual(sample))
                    throw new IOException("Authenticated attachment changed file contents");
            }
            finally { selection.Delete(true); }
            if (udp)
            {
                while (!attempt.RequestQuality(30, 4_000_000)) await Task.Delay(25, token);
                while (!attempt.InputReady) await Task.Delay(25, token);
                if (attempt.CurrentBitrate != 4_000_000 || !attempt.RequestQuality(30, 8_000_000, automatic: true))
                    throw new IOException("Manual quality or return to automatic rejected");
                while (!attempt.InputReady) await Task.Delay(25, token);
                if (attempt.CurrentBitrate != 8_000_000) throw new IOException("Automatic ceiling not restored");
                Console.WriteLine("PASS manual and automatic quality with presented generations");
                var requested = new VideoSettings(30, 8_000_000, 1);
                if (!attempt.RequestQuality(requested, false, allowReduction: false)) throw new IOException("Manual ceiling rejected");
                for (int i = 0; i <= 12; i++)
                    attempt.ObserveRefresh(new(i, 240, i * 30, i * 100_000, 0, 99));
                if (attempt.RefreshOffer != NetworkRefresh.Weak || attempt.ResolveRefresh(NetworkRefresh.Stable, true) ||
                    !attempt.ResolveRefresh(NetworkRefresh.Weak, true) || attempt.ResolveRefresh(NetworkRefresh.Weak, true))
                    throw new IOException("Refresh suggestion was missing, stale or applied twice");
                while (!attempt.QualityReady) await Task.Delay(25, token);
                if (attempt.CurrentQuality is not { Refresh: NetworkRefresh.Weak, FramesPerSecond: 30,
                    Bitrate: 8_000_000, MaximumHeight: null })
                    throw new IOException("Host did not confirm session-only refresh change");
                var confirmed = attempt.CurrentQuality;
                for (int i = 100; i <= 130; i++)
                    attempt.ObserveRefresh(new(i, 25, i * 30, i * 100_000, 0, 100));
                if (!attempt.ResolveRefresh(NetworkRefresh.Stable, false) || attempt.RefreshOffer.HasValue ||
                    attempt.CurrentQuality != confirmed || !attempt.QualityReady)
                    throw new IOException("Dismissing stable suggestion changed the confirmed GOP");
                for (int i = 131; i <= 180; i++)
                    attempt.ObserveRefresh(new(i, 25, i * 30, i * 100_000, 0, 100));
                if (attempt.RefreshOffer.HasValue) throw new IOException("Dismissed suggestion returned during cooldown");
                Console.WriteLine("PASS weak network offer, stale rejection, confirmed GOP-only change and stable dismissal cooldown");
                async Task LossPair()
                {
                    attempt.LargeFrameLost();
                    await Task.Delay(850, token);
                    attempt.LargeFrameLost();
                }
                await LossPair();
                if (!attempt.QualityReady || attempt.CurrentMaximumHeight is not null ||
                    !attempt.RequestQuality(requested, false, allowReduction: true))
                    throw new IOException("Large frame loss ignored scaling opt-out");
                await LossPair();
                while (!attempt.QualityReady) await Task.Delay(25, token);
                if (attempt.CurrentMaximumHeight != 1080 || attempt.CurrentBitrate != 5_000_000)
                    throw new IOException("Large frame loss failed to protect the video stream");
                if (!attempt.RequestWindowHeight(2160) || attempt.CurrentMaximumHeight != 1080 || !attempt.QualityReady)
                    throw new IOException("Window resize bypassed temporary protection");
                Console.WriteLine("PASS injected large-frame losses, scaling opt-out, 1080p protection and window ceiling");
                var low = DesktopVideoOptions.Select(RelaxDesk.Windows.Connection.ViewerPreferences.OfficeDefaults, 2);
                while (!attempt.RequestQuality(DesktopVideoOptions.Settings(low), low.AutomaticVideoQuality))
                {
                    if (!client.SupportsVideoScaling) throw new IOException("Missing scaling negotiation");
                    await Task.Delay(25, token);
                }
                while (!attempt.InputReady) await Task.Delay(25, token);
                if (attempt.CurrentMaximumHeight != 720 || attempt.CurrentBitrate != 2_000_000)
                    throw new IOException("Low-bandwidth tier not presented");
                Console.WriteLine("PASS live low-bandwidth preset and negotiated 720p ceiling");
                if (SessionWindow.WindowQualityHeight(1280, 1200, 1920, 1080) != 720 ||
                    SessionWindow.WindowQualityHeight(2560, 1440, 1920, 1080) != 1440 ||
                    SessionWindow.WindowQualityHeight(5120, 2880, 1920, 1080) != null)
                    throw new IOException("Window quality did not account for aspect ratio");
                var ceiling = attempt.AutomaticCeiling;
                while (!attempt.RequestWindowHeight(1080)) await Task.Delay(25, token);
                while (!attempt.QualityReady) await Task.Delay(25, token);
                if (attempt.CurrentMaximumHeight != 1080 || attempt.AutomaticCeiling != ceiling)
                    throw new IOException("Window resolution overwrote automatic preferences");
                Console.WriteLine("PASS aspect-aware window resolution and independent automatic quality");
            }
            if (soakSeconds > 0)
            {
                drain = hostEvents.BaseStream.CopyToAsync(Stream.Null, token);
                await ObserveSoak(attempt, running, host, soakSeconds, token);
            }
            await attempt.Disconnect();
            try { await running; } catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            Console.WriteLine("PASS password, full fingerprint, approval, synthetic input applied, display switch, shortcut, scoped upload and disconnect");
        }
        finally
        {
            surface.RichInput = null;
            surface.RenderInvalidated = null;
            attempt.Stop();
            if (running is not null) await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Dispatcher.UIThread.InvokeAsync(windows.End);
            if (fileRecovery && !host.HasExited)
            {
                try
                {
                    await approvals.WriteLineAsync("STOP");
                    await approvals.FlushAsync();
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch (Exception error) when (error is IOException or TimeoutException) { }
            }
            if (!host.HasExited) { host.Kill(true); await host.WaitForExitAsync(); }
            if (drain is not null) await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            root.Delete(true);
        }

        void VerifyBlocked()
        {
            token.ThrowIfCancellationRequested();
            if (attempt.TryInput(new("key", VirtualKey: 65)) || displayed.Reader.TryPeek(out _) || attempt.Submitted != 0)
                throw new IOException("Rejected attempt accepted input or presented a frame");
            Console.WriteLine($"PASS {scenario} blocked connection, presentation and input");
        }

        async Task VerifyInput(long generation, int expectedCount = 2)
        {
            int count = 0;
            while (await hostEvents.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith("test_display_input ", StringComparison.Ordinal)) continue;
                if (!line.StartsWith($"test_display_input generation={generation} ", StringComparison.Ordinal))
                    throw new IOException("Host applied stale input");
                if (++count == expectedCount) return;
            }
            throw new IOException("Missing input acknowledgement");
        }

        async Task<DisplaySessionInfo> WaitDisplay()
        {
            var next = displayed.Reader.ReadAsync(token).AsTask();
            if (await Task.WhenAny(next, running!) == running) await running!;
            return await next;
        }

        async Task<JsonElement> Event(string name)
        {
            while (await hostEvents.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith("RD_EVENT ", StringComparison.Ordinal)) continue;
                using var json = JsonDocument.Parse(line[9..]);
                if (json.RootElement.GetProperty("type").GetString() == name) return json.RootElement.Clone();
            }
            throw new IOException("Missing " + name);
        }
    }
}
