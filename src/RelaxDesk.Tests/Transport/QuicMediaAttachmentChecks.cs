using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using RelaxDesk.Core.Connection;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

internal static class QuicMediaAttachmentChecks
{
    private sealed class MillisecondClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
    }

    public static async Task<int> Run()
    {
        int count = 0;
        void Check(bool condition)
        {
            if (!condition) throw new IOException($"QUIC media attachment check {count + 1} failed");
            count++;
        }

        var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddMinutes(1));
        var foreign = new SessionTicket(DateTimeOffset.UtcNow.AddMinutes(1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        async Task Verify(SessionTicket expected, Func<Stream, Task> client, bool accepted, int selected = 0)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using var viewer = new TcpClient();
                await viewer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
                using var host = await listener.AcceptTcpClientAsync(timeout.Token);
                var serving = QuicMediaAttachment.Accept(host.GetStream(), expected, 1100, timeout.Token);
                await client(viewer.GetStream());
                try
                {
                    int result = await serving;
                    Check(accepted && result == selected);
                }
                catch (AuthenticationException) { Check(!accepted); }
            }
            finally { listener.Stop(); }
        }

        Task Bind(Stream stream, string supplied, int width, int code = 0) =>
            Wire.Write(stream, new("quic-media-bind-v2", Width: width, Text: supplied, Code: code), timeout.Token);

        await Verify(ticket, stream => Bind(stream, foreign.Value, 1200), false);
        await Verify(ticket, stream => Bind(stream, ticket.Value, 1200, 1), false);
        await Verify(ticket, stream => Bind(stream, ticket.Value, 1201), false);
        await Verify(ticket, async stream => Check(await QuicMediaAttachment.Connect(stream, ticket.Value, 1200, timeout.Token) == 1100), true, 1100);
        await Verify(ticket, stream => Bind(stream, ticket.Value, 1100), false);
        var expired = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(-1));
        await Verify(expired, stream => Bind(stream, expired.Value, 1000), false);
        var smaller = new SessionTicket(DateTimeOffset.UtcNow.AddMinutes(1));
        await Verify(smaller, async stream => Check(await QuicMediaAttachment.Connect(stream, smaller.Value, 850, timeout.Token) == 850), true, 850);
        Console.WriteLine($"PASS {count} QUIC media attachment contracts over reliable loopback stream; transport encryption verified separately");
        count += await VerifyDatagramBinding(timeout.Token);
        var offer = QuicRecoveryProtocol.Offer(2, 42100, ticket.Value);
        using (var recoveryWire = new MemoryStream())
        {
            await Wire.Write(recoveryWire, offer, timeout.Token);
            recoveryWire.Position = 0;
            Check(QuicRecoveryProtocol.IsOffer(await Wire.Read(recoveryWire, timeout.Token, 2048), 1));
        }
        Check(!QuicRecoveryProtocol.IsOffer(offer, 2));
        Check(!QuicRecoveryProtocol.IsOffer(offer with { QuicPort = 0 }, 1));
        Check(!QuicRecoveryProtocol.IsOffer(offer with { QuicTicket = "1234" }, 1));
        Check(!QuicRecoveryProtocol.IsOffer(offer with { DeviceKey = "unexpected" }, 1));
        Check(QuicRecoveryProtocol.ReadResult(QuicRecoveryProtocol.Result(2, 1100), 2, 1100) == 1100);
        Check(QuicRecoveryProtocol.ReadResult(QuicRecoveryProtocol.Result(2, 0), 2, 1100) == 0);
        foreach (var invalid in new[] { QuicRecoveryProtocol.Result(1, 1100), QuicRecoveryProtocol.Result(2, 1200), QuicRecoveryProtocol.Result(2, 1100) with { Code = 1 } })
        {
            bool rejected = false;
            try { QuicRecoveryProtocol.ReadResult(invalid, 2, 1100); }
            catch (AuthenticationException) { rejected = true; }
            Check(rejected);
        }
        var relay = QuicRecoveryProtocol.RelayOffer(7, ticket.Value);
        Check(QuicRecoveryProtocol.IsRelayOffer(relay, 6));
        Check(!QuicRecoveryProtocol.IsRelayOffer(relay, 7));
        Check(!QuicRecoveryProtocol.IsRelayOffer(relay with { QuicPort = 1 }, 6));
        Check(!QuicRecoveryProtocol.IsRelayOffer(relay with { Text = "candidate" }, 6));
        Check(!QuicRecoveryProtocol.IsOffer(relay, 6));
        Check(!QuicRecoveryProtocol.IsFallback(new("media-fallback-v2")));
        Check(!QuicRecoveryProtocol.IsFallback(QuicRecoveryProtocol.Fallback(-1)));
        Check(!QuicRecoveryProtocol.IsFallback(QuicRecoveryProtocol.Fallback(5) with { Code = 1 }));
        foreach (var (index, delay) in new[] { 5, 15, 60, 180, 300, 300 }.Index())
            Check(QuicRecoveryProtocol.RelayInterval(index + 1, .5) == TimeSpan.FromSeconds(delay));
        var clock = new MillisecondClock();
        var loss = new RelayFrameLoss();
        Check(!loss.Observe(clock, 0, 0));
        Check(!loss.Observe(clock, 1000, 3)); // one severe interval
        Check(!loss.Observe(clock, 2000, 5)); // below the absolute threshold
        Check(!loss.Observe(clock, 3000, 8));
        Check(!loss.Observe(clock, 20000, 8)); // idle desktop
        for (int i = 1; i <= 10; i++) Check(!loss.Observe(clock, 20000 + i * 100, 11)); // 3/13
        for (int i = 1; i <= 6; i++) Check(!loss.Observe(clock, 21000 + i * 1000 / 6, 14)); // 3/9
        Check(loss.Observe(clock, 23000, 17));
        Check(!new RelayFrameLoss().Observe(clock, 23000, 17)); // independent generation
        await VerifyLateFrames(timeout.Token);
        Console.WriteLine("PASS QUIC recovery offer/result framing, replay and bound-budget checks");
        if (OperatingSystem.IsWindows() && QuicListener.IsSupported)
        {
            await VerifyPinnedQuic(timeout.Token);
            count++;
        }
        await VerifyCandidateCancellation();
        await VerifyRouteCancellation(false);
        await VerifyRouteCancellation(true);
        await VerifyRecoveryDeadline();
        count++;
        await Task.WhenAll(VerifySlowRgbFallback(), VerifySlowAvcFallback(), VerifyLiveAvcDeadline());
        count += 3;
        return count;
    }

    private static async Task VerifyLiveAvcDeadline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var frame = new MediaFrame(MediaCodec.H264, 1, 0, 640, 360, true, false, 0, 0, [], new byte[65536]);
        using var control = new MemoryStream();
        using var slow = new SlowMediaStream(TimeSpan.FromMilliseconds(850), 8192);
        await MediaProtocol.Write(slow, frame with { Sequence = 2 }, timeout.Token);
        slow.Position = 0;
        int reads = 0;
        var udp = new ReadChannel("UDP", _ => ++reads == 1 ? Task.FromResult(frame)
            : Task.FromException<MediaFrame>(new DatagramSilenceException()));
        var channel = new AutoFallbackVideoChannel(udp, new TcpTlsVideoChannel(slow, false, false),
            control, () => { }, _ => { });
        if (await channel.Read(timeout.Token) != frame) throw new IOException("Missing initial UDP key");
        try { await channel.Read(timeout.Token); }
        catch (IOException error) when (error.InnerException is TimeoutException && channel.TransportRevision == 0)
        {
            Console.WriteLine("PASS initial AVC grace does not extend a live handoff");
            return;
        }
        throw new IOException("Unexpected deadline extension after initial UDP delivery");
    }

    private static async Task VerifySlowAvcFallback()
    {
        static double Grace(int bytes, int idle, int elapsed) =>
            AutoFallbackVideoChannel.InitialKeyGrace(bytes, TimeSpan.FromMilliseconds(idle),
                TimeSpan.FromMilliseconds(elapsed)).TotalMilliseconds;
        if (Grace(16383, 0, 5000) != 0 || Grace(16384, 3000, 5000) != 0 ||
            Grace(16384, 1800, 5000) != 1200 || Grace(65536, 0, 9800) != 200 || Grace(65536, 0, 10000) != 0)
            throw new IOException("Unexpected initial AVC grace");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        byte[] payload = new byte[64 * 1024];
        new Random(14).NextBytes(payload);
        var frame = new MediaFrame(MediaCodec.H264, 2, 0, 640, 360, true, false, 0, 0, [], payload);
        using var control = new MemoryStream();
        using var slow = new SlowMediaStream(TimeSpan.FromMilliseconds(700), 8192);
        await MediaProtocol.Write(slow, frame, timeout.Token);
        slow.Position = 0;
        var udp = new ReadChannel("UDP", _ => Task.FromException<MediaFrame>(new DatagramSilenceException()));
        bool extended = false;
        var channel = new AutoFallbackVideoChannel(udp, new TcpTlsVideoChannel(slow, false, false), control,
            () => { }, _ => { }, diagnostic: text => extended |= text.Contains("phase=initial_key"));
        var delivered = await channel.Read(timeout.Token);
        if (!extended || !delivered.Data.AsSpan().SequenceEqual(payload) || channel.TransportRevision != 1)
            throw new IOException("A progressing initial AVC key did not complete TCP fallback");

        foreach (var other in new[] { frame with { KeyFrame = false }, frame with { Data = payload[..65535] },
                                      frame with { Codec = MediaCodec.Hevc, HardwareEncoded = true } })
        {
            using var body = new MemoryStream();
            await MediaProtocol.Write(body, other, timeout.Token);
            body.Position = 0;
            await new TcpTlsVideoChannel(body, false, false).ReadInitialStandby(
                _ => throw new IOException("Not a large AVC key"));
        }
        Console.WriteLine("PASS bounded first AVC key read with progress and header checks");
    }

    internal static async Task VerifySlowRgbFallback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        byte[] payload = new byte[6 * 1024];
        new Random(13).NextBytes(payload);
        var frame = new MediaFrame(MediaCodec.DeflateBgra, 1, 0, 640, 360, true, false, 0, 0, [], payload);
        using var control = new MemoryStream();
        using var slow = new SlowMediaStream(TimeSpan.FromMilliseconds(900));
        await MediaProtocol.Write(slow, frame, timeout.Token);
        slow.Position = 0;
        var udp = new ReadChannel("UDP", _ => Task.FromException<MediaFrame>(new DatagramSilenceException()));
        string? reason = null;
        var channel = new AutoFallbackVideoChannel(udp, new TcpTlsVideoChannel(slow, false, false), control,
            () => { }, value => reason = value);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var delivered = await channel.Read(timeout.Token);
        if (!delivered.Data.AsSpan().SequenceEqual(payload) || timer.Elapsed <= TimeSpan.FromSeconds(5) ||
            channel.TransportName != "TCP/TLS" || channel.TransportRevision != 1 || reason != "udp-datagrams-silent")
            throw new IOException("An advancing RGB frame did not complete the TCP fallback");

        using var stalled = new SlowMediaStream(Timeout.InfiniteTimeSpan);
        await MediaProtocol.Write(stalled, frame, timeout.Token);
        stalled.Position = 0;
        try { await new TcpTlsVideoChannel(stalled, false, false).Read(timeout.Token); }
        catch (IOException error) when (error.Message == "RGB frame read stalled" && ConnectionRecovery.IsTransient(error))
        {
            Console.WriteLine("PASS Auto accepted a progressing RGB fallback beyond five seconds and rejected a stalled RGB body");
            return;
        }
        throw new IOException("A stalled RGB body did not time out");
    }

    private sealed class SlowMediaStream(TimeSpan delay, int chunk = 1024) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= MediaProtocol.HeaderSize) await Task.Delay(delay, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
        }
    }

    internal static async Task<int> VerifyBootstrapFallback()
    {
        using var control = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var standby = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = new MediaFrame(MediaCodec.H264, 1, 0, 1280, 720, true, false, 0, 0, [], [1]);
        var next = key;
        string? reason = null;
        var channel = new AutoFallbackVideoChannel(new ReadChannel("UDP", _ => Task.FromResult(next)),
            new ReadChannel("TCP/TLS", _ => standby.Task), control, () => { }, value => reason = value,
            bootstrapStalled: () => true);
        if (await channel.Read(timeout.Token) != key || control.Length != 0)
            throw new IOException("Fresh UDP IDR must win over a stale bootstrap signal");
        next = key with { Sequence = 2, KeyFrame = false };
        var pending = channel.Read(timeout.Token);
        var replacement = key with { Sequence = 3 };
        standby.SetResult(replacement);
        if (await pending != replacement || reason != "udp-bootstrap-stalled" || channel.TransportRevision != 1)
            throw new IOException("Undecodable UDP stream did not move to standby");
        control.Position = 0;
        if (await Wire.Read(control, timeout.Token) != QuicRecoveryProtocol.Fallback(0))
            throw new IOException("Missing bootstrap fallback request");
        using var stalledControl = new MemoryStream();
        var reliable = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool waiting = false;
        var stalled = new AutoFallbackVideoChannel(new ReadChannel("UDP", async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }), new ReadChannel("TCP/TLS", _ => reliable.Task), stalledControl, () => { }, value => reason = value,
            bootstrapStalled: () => waiting);
        var blocked = stalled.Read(timeout.Token);
        stalled.PollBootstrap();
        if (stalledControl.Length != 0) throw new IOException("Idle desktop incorrectly requested fallback");
        waiting = true;
        stalled.PollBootstrap();
        while (stalledControl.Length == 0) await Task.Delay(5, timeout.Token);
        reliable.SetResult(replacement);
        if (await blocked != replacement || reason != "udp-bootstrap-timeout")
            throw new IOException("Missing UDP frame held up a confirmed TCP replacement");
        return 5;
    }

    private static async Task VerifyLateFrames(CancellationToken ct)
    {
        using var control = new MemoryStream();
        var key = new MediaFrame(MediaCodec.H264, 10, 0, 1280, 720, true, false, 0, 0, [], [1]);
        var standby = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, datagrams = 0;
        var tcp = new ReadChannel("TCP/TLS", _ => ++reads switch
        {
            1 => Task.FromResult(key),
            2 => standby.Task,
            3 => Task.FromResult(key with { Sequence = 13, KeyFrame = false }),
            _ => Task.FromResult(key with { Sequence = 14 })
        });
        var udp = new ReadChannel("UDP", _ => ++datagrams switch
        {
            1 => Task.FromResult(key with { Sequence = 9 }),
            2 => Task.FromResult(key with { Sequence = 11, KeyFrame = false }),
            3 => Task.FromResult(key with { Sequence = 12 }),
            _ => Task.FromException<MediaFrame>(new IOException("lost"))
        });
        var channel = new AutoFallbackVideoChannel(null, tcp, control, () => { }, _ => { }, allowRecovery: true);
        if ((await channel.Read(ct)).Sequence != 10 || !channel.StageRecovery(udp, 5) ||
            channel.StageRecovery(udp, 6) || (await channel.Read(ct)).Sequence != 12)
            throw new IOException("Stale UDP key frame or concurrent offer selected");
        var pending = channel.Read(ct);
        while (control.Length == 0) await Task.Delay(1, ct);
        standby.SetResult(key);
        if ((await pending).Sequence != 14 || channel.StageRecovery(udp, 5))
            throw new IOException("Stale or dependent standby frame selected");
        control.Position = 0;
        if (await Wire.Read(control, ct) != QuicRecoveryProtocol.Fallback(5))
            throw new IOException("A failed offer replaced the active fallback sequence");
        Console.WriteLine("PASS viewer fallback keeps active sequence and skips stale frames in both directions");
    }

    private static async Task VerifyCandidateCancellation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var control = new MemoryStream();
        var key = new MediaFrame(MediaCodec.H264, 50, 0, 1280, 720, true, false, 0, 0, [], [1]);
        var standby = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, closed = 0;
        var tcp = new ReadChannel("TCP/TLS", _ => ++reads switch
        {
            1 => Task.FromResult(key),
            2 => standby.Task,
            3 => Task.FromResult(key with { Sequence = 51, KeyFrame = false }),
            _ => Task.FromResult(key with { Sequence = 52 })
        });
        var udp = new ReadChannel("UDP", _ => Task.FromException<MediaFrame>(new IOException("Candidate lost")));
        var channel = new AutoFallbackVideoChannel(null, tcp, control, () =>
        {
            closed++;
            standby.SetResult(key with { Sequence = 49 });
        }, _ => throw new IOException("Candidate was never active"), allowRecovery: true);
        if ((await channel.Read(deadline.Token)).Sequence != 50 || !channel.StageRecovery(udp, 9))
            throw new IOException("Could not stage lost candidate");
        var fallback = await channel.Read(deadline.Token);
        control.Position = 0;
        if (fallback.Sequence != 52 || !fallback.KeyFrame || closed != 1 || reads != 4 ||
            channel.TransportRevision != 0 || await Wire.Read(control, deadline.Token) != QuicRecoveryProtocol.Fallback(9))
            throw new IOException($"Candidate failure resumed on stale or dependent standby frame {fallback.Sequence}");
        Console.WriteLine("PASS failed first UDP read skips stale and dependent WSS frames without publishing a new path");
    }

    private static async Task VerifyRouteCancellation(bool active)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var route = new CancellationTokenSource();
        using var wire = new MemoryStream();
        var first = new MediaFrame(MediaCodec.H264, 20, 0, 1280, 720, true, false, 0, 0, [], [1]);
        var standby = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        int tcpReads = 0, udpReads = 0, closed = 0;
        var tcp = new ReadChannel("TCP/TLS", _ => ++tcpReads == 1 ? Task.FromResult(first) : standby.Task);
        var udp = new ReadChannel("UDP", async token =>
        {
            if (active && ++udpReads == 1) return first with { Sequence = 21 };
            await Task.Delay(Timeout.Infinite, token);
            throw new IOException("Unexpected completion");
        });
        var channel = new AutoFallbackVideoChannel(null, tcp, wire, () => ++closed, _ => { }, allowRecovery: true);
        await channel.Read(stop.Token);
        if (!channel.StageRecovery(udp, 6, route.Token)) throw new IOException("Could not stage Relay route");
        if (active && (await channel.Read(stop.Token)).Sequence != 21) throw new IOException("Missing UDP start");
        long beforeCut = System.Diagnostics.Stopwatch.GetTimestamp();
        var resumed = channel.Read(stop.Token);
        route.Cancel();
        while (wire.Length == 0) await Task.Delay(1, stop.Token);
        standby.TrySetResult(first with { Sequence = 22 });
        if ((await resumed).Sequence != 22 || closed != 1 || channel.TransportName != "TCP/TLS" ||
            channel.TransportRevision != (active ? 2 : 0)) throw new IOException("Unexpected route loss outcome");
        wire.Position = 0;
        if (await Wire.Read(wire, stop.Token) != QuicRecoveryProtocol.Fallback(6) || wire.Position != wire.Length)
            throw new IOException("Wrong fallback generation after route loss");
        if (active ? channel.LastFallback is not (6, var started) || started < beforeCut : channel.LastFallback is not null)
            throw new IOException("Fallback timing must belong to the active generation only");
        Console.WriteLine($"PASS lost route during {(active ? "active video" : "first frame")} recovers WSS once");
    }

    private static async Task VerifyRecoveryDeadline()
    {
        using var control = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tcpFrame = new TaskCompletionSource<MediaFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = new MediaFrame(MediaCodec.H264, 500, 0, 1280, 720, true, false, 0, 0, [], [1]);
        int deltas = 0, closed = 0;
        var tcp = new ReadChannel("TCP/TLS", ct => tcpFrame.Task.WaitAsync(ct));
        var udp = new ReadChannel("UDP", async ct =>
        {
            await Task.Delay(25, ct);
            return key with { Sequence = ++deltas, KeyFrame = false };
        });
        var channel = new AutoFallbackVideoChannel(null, tcp, control, () =>
        {
            closed++;
            tcpFrame.SetResult(key);
        }, _ => throw new IOException("A delta frame activated UDP"), allowRecovery: true);
        if (!channel.StageRecovery(udp, 7)) throw new IOException("QUIC fixture could not stage the candidate");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var delivered = await channel.Read(timeout.Token);
        control.Position = 0;
        if (delivered != key || channel.TransportName != "TCP/TLS" || closed != 1 || deltas < 5 ||
            timer.Elapsed < QuicRecoveryProtocol.FirstFrameLimit - TimeSpan.FromMilliseconds(250) ||
            await Wire.Read(control, timeout.Token) != QuicRecoveryProtocol.Fallback(7))
            throw new IOException("QUIC recovery did not expire while receiving undecodable frames");
        Console.WriteLine($"PASS QUIC recovery first-frame deadline after {deltas} UDP delta frames; TCP key frame and fallback request");
    }

    private sealed class ReadChannel(string name, Func<CancellationToken, Task<MediaFrame>> read) : IVideoFrameChannel
    {
        public string TransportName => name;
        public Task<MediaFrame> Read(CancellationToken cancellation) => read(cancellation);
        public Task Write(MediaFrame frame, CancellationToken cancellation) => throw new NotSupportedException();
    }

    private static async Task<int> VerifyDatagramBinding(CancellationToken cancellation)
    {
        int count = 0;
        void Check(bool condition)
        {
            if (!condition) throw new IOException($"QUIC datagram binding check {count + 1} failed");
            count++;
        }

        async Task Reject(Func<Task> operation)
        {
            try { await operation(); }
            catch (AuthenticationException) { count++; return; }
            throw new IOException("QUIC datagram binding accepted an invalid offer");
        }

        var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddMinutes(1));
        using var viewer = new DatagramFixture(1200);
        await Reject(() => QuicDatagramAttachment.Connect(viewer, "00", cancellation));
        await Reject(() => QuicDatagramAttachment.Connect(viewer, new string('z', 64), cancellation));
        Check(viewer.Sent is null);

        byte[] response = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(response, 0x31435152);
        BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), 1100);
        viewer.Incoming = response;
        Check(await QuicDatagramAttachment.Connect(viewer, ticket.Value, cancellation) == 1100);
        Check(viewer.SendBuffer.Span.IndexOfAnyExcept((byte)0) == -1);

        using var invalidHost = new DatagramFixture(1) { Incoming = viewer.Sent! };
        await Reject(() => QuicDatagramAttachment.Accept(invalidHost, ticket, cancellation));
        Check(invalidHost.Sent is null);
        using var host = new DatagramFixture(1100) { Incoming = viewer.Sent! };
        var foreign = new SessionTicket(DateTimeOffset.UtcNow.AddMinutes(1));
        await Reject(() => QuicDatagramAttachment.Accept(host, foreign, cancellation));
        Check(await QuicDatagramAttachment.Accept(host, ticket, cancellation) == 1100);
        Check(host.Sent!.AsSpan().SequenceEqual(response));
        await Reject(() => QuicDatagramAttachment.Accept(host, ticket, cancellation));
        // Once consumed, only exact duplicates on the original channel may get an identical
        // response. A foreign ticket, changed budget, completed result or cancellation ends it.
        foreach (string fault in new[] { "none", "ticket", "budget", "closed", "cancelled" })
        {
            var oneUse = new SessionTicket(DateTimeOffset.UtcNow.AddMinutes(1));
            await QuicDatagramAttachment.Connect(viewer, oneUse.Value, cancellation);
            using var endpoint = new DatagramFixture(1100) { Incoming = viewer.Sent! };
            var probe = new QuicDatagramAttachment.RelayProbe(3);
            Check(await QuicDatagramAttachment.Accept(endpoint, oneUse, cancellation, probe) == 1100);
            byte[] duplicate = viewer.Sent!.ToArray();
            if (fault == "ticket") duplicate[8] ^= 1;
            if (fault == "budget") duplicate[4] ^= 1;
            endpoint.Incoming = duplicate;
            var result = new TaskCompletionSource();
            if (fault == "closed") result.SetResult();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            if (fault == "cancelled") deadline.Cancel();
            await probe.RepeatConfirmation(result.Task, deadline.Token);
            Check(endpoint.Sends == (fault == "none" ? 3 : 1) && endpoint.Sent!.AsSpan().SequenceEqual(response));
            Check(!probe.Report("bound").Contains(oneUse.Value));
            endpoint.Incoming = viewer.Sent!;
            await probe.RepeatConfirmation(result.Task, cancellation);
            Check(endpoint.Sends == (fault == "none" ? 3 : 1));
            await Reject(() => QuicDatagramAttachment.Accept(endpoint, oneUse, cancellation));
        }

        var late = new QuicDatagramAttachment.RelayProbe(4) { PendingConfirmations = 1 };
        byte[] invalid = response.ToArray();
        invalid[4] ^= 1;
        viewer.Incoming = invalid;
        Check((await late.ReceiveVideo(viewer, 1100, cancellation)).Span.SequenceEqual(invalid));
        Check(late.PendingConfirmations == 1);
        viewer.Incoming = response;
        int before = viewer.Reads;
        Check((await late.ReceiveVideo(viewer, 1100, cancellation)).Span.SequenceEqual(response));
        Check(viewer.Reads == before + 2 && late.PendingConfirmations == 0);
        Console.WriteLine($"PASS {count} QUIC datagram binding contracts using in-memory datagrams");
        return count;
    }

    private sealed class DatagramFixture(int capacity) : IQuicDatagrams
    {
        public ReadOnlyMemory<byte> Incoming { get; set; }
        public byte[]? Sent { get; private set; }
        public ReadOnlyMemory<byte> SendBuffer { get; private set; }
        public Task<int> WaitForBudget(CancellationToken cancellation) => Task.FromResult(capacity);
        public int Sends { get; private set; }
        public int Reads { get; private set; }
        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Reads++;
            return ValueTask.FromResult(Incoming);
        }
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
        {
            Sends++;
            SendBuffer = data;
            Sent = data.ToArray();
            return ValueTask.CompletedTask;
        }
        public void Dispose() { }
    }

    [SupportedOSPlatform("windows")]
    private static async Task VerifyPinnedQuic(CancellationToken cancellation)
    {
        using var certificate = SessionCertificate.Create();
        byte[] expectedPin = certificate.GetCertHash(HashAlgorithmName.SHA256);
        var protocol = new SslApplicationProtocol("relaxdesk-media-attachment-test");
        await using var listener = await QuicListener.ListenAsync(new()
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApplicationProtocols = [protocol],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 1,
                DefaultStreamErrorCode = 1,
                MaxInboundBidirectionalStreams = 1,
                ServerAuthenticationOptions = new() { ApplicationProtocols = [protocol], ServerCertificate = certificate }
            })
        }, cancellation);
        var pending = listener.AcceptConnectionAsync(cancellation);
        await using var client = await QuicConnection.ConnectAsync(new()
        {
            RemoteEndPoint = listener.LocalEndPoint,
            DefaultCloseErrorCode = 1,
            DefaultStreamErrorCode = 1,
            ClientAuthenticationOptions = new()
            {
                TargetHost = "RelaxDesk",
                ApplicationProtocols = [protocol],
                RemoteCertificateValidationCallback = (_, peer, _, _) => peer is not null &&
                                                                         CryptographicOperations.FixedTimeEquals(peer.GetCertHash(HashAlgorithmName.SHA256), expectedPin)
            }
        }, cancellation);
        await using var server = await pending;
        var ticket = new SessionTicket(DateTimeOffset.UtcNow.AddSeconds(10));
        var incoming = server.AcceptInboundStreamAsync(cancellation);
        await using var outgoing = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellation);
        var viewer = QuicMediaAttachment.Connect(outgoing, ticket.Value, 1150, cancellation);
        await using var stream = await incoming;
        int hostBudget = await QuicMediaAttachment.Accept(stream, ticket, 1100, cancellation);
        if (hostBudget != 1100 || await viewer != hostBudget)
            throw new IOException("Pinned QUIC attachment negotiated different media budgets");
        Console.WriteLine("PASS one-use media binding over a real certificate-pinned QUIC stream");
    }
}
