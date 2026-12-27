using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Audio;

namespace RelaxDesk.Windows.Verification;

public static class AudioStreamContracts
{
    private sealed class AudioCarrier : IQuicDatagrams
    {
        public Task<int> WaitForBudget(CancellationToken cancellation) => Task.FromResult(1200);
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation) => ValueTask.CompletedTask;
        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class FirstWriteGate : MemoryStream
    {
        public int Writes { get; private set; }
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            if (Entered.TrySetResult()) await Resume.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class Endpoint : IAudioEndpoint
    {
        public readonly ConcurrentQueue<AudioFrame> Capture = new();
        public readonly ConcurrentQueue<byte[]> Written = new();
        public readonly TaskCompletionSource Attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Writable = true;
        public int MaximumWriteBytes = int.MaxValue;
        public bool IsDefaultDevice() => true;
        public AudioFrame? Read() => Capture.TryDequeue(out var frame) ? frame : null;
        public int Write(ReadOnlySpan<byte> samples)
        {
            Attempted.TrySetResult();
            if (!Volatile.Read(ref Writable)) return 0;
            int count = Math.Min(samples.Length, MaximumWriteBytes);
            Written.Enqueue(samples[..count].ToArray()); return count;
        }
        public void Flush() { }
        public void Dispose() { }
    }

    private static long Now() => (long)(Stopwatch.GetTimestamp() * (10_000_000d / Stopwatch.Frequency));
    private static AudioFrame Frame(long sequence, bool discontinuity, byte value) => new(sequence, Now(), discontinuity, Enumerable.Repeat(value, 1920).ToArray());

    public static async Task Run()
    {
        int checks = 0;
        void Check(bool value, string message) { if (!value) throw new IOException(message); checks++; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task Until(Func<bool> condition) { while (!condition()) await Task.Delay(5, timeout.Token); }
        async Task WithPair(Func<NetworkStream, NetworkStream, Task> work)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
                using var server = await listener.AcceptTcpClientAsync(timeout.Token);
                await work(client.GetStream(), server.GetStream());
            }
            finally { listener.Stop(); }
        }
        await WithPair(async (writer, reader) =>
        {
            var endpoint = new Endpoint();
            await using var receiver = new AudioStreamSession(reader, false, () => endpoint, timeout.Token);
            var first = Frame(1, true, 17);
            await AudioProtocol.Write(writer, first, timeout.Token);
            await Until(() => receiver.Packets == 1);
            await Task.Delay(100, timeout.Token);
            Check(endpoint.Written.TryDequeue(out var output) && output.SequenceEqual(first.Data), "Discontinuity discarded the first real audio packet");
            Check(endpoint.Written.IsEmpty, "Audio samples duplicated");
        });
        await WithPair(async (writer, reader) =>
        {
            var endpoint = new Endpoint { Writable = false };
            await using var receiver = new AudioStreamSession(reader, false, () => endpoint, timeout.Token);
            await AudioProtocol.Write(writer, Frame(1, false, 11), timeout.Token);
            await endpoint.Attempted.Task.WaitAsync(timeout.Token);
            var replacement = Frame(2, true, 22);
            await AudioProtocol.Write(writer, replacement, timeout.Token);
            await Until(() => receiver.Packets == 2);
            await Task.Delay(30, timeout.Token);
            Volatile.Write(ref endpoint.Writable, true);
            await Task.Delay(100, timeout.Token);
            Check(endpoint.Written.TryDequeue(out var output) && output.SequenceEqual(replacement.Data), "Discontinuity lost new samples or retained old pending samples");
            Check(endpoint.Written.IsEmpty, "Stale audio replayed after discontinuity");
        });
        await WithPair(async (reader, writer) =>
        {
            var endpoint = new Endpoint();
            await using var sender = new AudioStreamSession(writer, true, () => endpoint, timeout.Token);
            await Task.Delay(120, timeout.Token);
            Check(sender.Packets == 0, "Empty loopback fabricated timed PCM and advanced the capture timeline");
            var actual = Frame(1, false, 31); endpoint.Capture.Enqueue(actual);
            var received = await AudioProtocol.Read(reader, timeout.Token);
            Check(received.Timestamp100Ns == actual.Timestamp100Ns && received.Data.SequenceEqual(actual.Data), "Capture changed real sample timing/data");
            await Task.Delay(100, timeout.Token);
            Check(sender.Packets == 1, "Capture inserted extra silence after a real packet");
            long baseTs = actual.Timestamp100Ns;
            for (int i = 1; i <= 6; i++)
                endpoint.Capture.Enqueue(new(i + 1, baseTs + i * 100_000, false, new byte[1920]));
            var firstSilence = await AudioProtocol.Read(reader, timeout.Token);
            var secondSilence = await AudioProtocol.Read(reader, timeout.Token);
            Check(AudioProtocol.IsSilent(firstSilence.Data) && AudioProtocol.IsSilent(secondSilence.Data), "Initial drain silence missing");
            await Until(() => sender.SuppressedSilentFrames == 4);
            Check(sender.Packets == 3, "Sustained silence was not suppressed");
            var resumed = new AudioFrame(8, baseTs + 700_000, false, Enumerable.Repeat((byte)77, 1920).ToArray());
            endpoint.Capture.Enqueue(resumed);
            var receivedResumed = await AudioProtocol.Read(reader, timeout.Token);
            Check(receivedResumed.Discontinuity && receivedResumed.Data.SequenceEqual(resumed.Data), "Audio resume after silence suppression did not mark discontinuity");
        });
        await WithPair(async (writer, reader) =>
        {
            // A valid endpoint may accept only a small prefix. Progress must
            // refill available capacity without adding a poll delay per prefix.
            var endpoint = new Endpoint { MaximumWriteBytes = 48 };
            await using var receiver = new AudioStreamSession(reader, false, () => endpoint, timeout.Token);
            var frame = Frame(1, false, 42);
            await AudioProtocol.Write(writer, frame, timeout.Token);
            await Until(() => receiver.Packets == 1);
            await Task.Delay(100, timeout.Token);
            Check(endpoint.Written.SelectMany(bytes => bytes).SequenceEqual(frame.Data), "Partial audio writes were throttled below real-time playback or changed PCM");
        });
        await WithPair(async (writer, reader) =>
        {
            var capture = new Endpoint();
            var render = new Endpoint { MaximumWriteBytes = 48 };
            var diagnostics = new ConcurrentQueue<string>();
            await using var sender = new AudioStreamSession(writer, true, () => capture, timeout.Token,
                frameDiagnostic: diagnostics.Enqueue);
            await using var receiver = new AudioStreamSession(reader, false, () => render, timeout.Token,
                frameDiagnostic: diagnostics.Enqueue);
            var frame = new AudioFrame(1, 99_950_000, false, Enumerable.Repeat((byte)42, 1920).ToArray());
            capture.Capture.Enqueue(frame);
            await Until(() => render.Written.Sum(bytes => bytes.Length) == frame.Data.Length);
            string[] stages = ["captured", "sent", "received", "wasapi_written"];
            Check(stages.All(stage => diagnostics.Contains(
                $"audio_frames stage={stage} source_window_start_100ns=0 window_seconds=10 frames=240")),
                "Four audio stages did not report the same completed source window while the session was active");
            await sender.DisposeAsync();
            await receiver.DisposeAsync();
            Check(stages.All(stage => diagnostics.Contains(
                $"audio_frames stage={stage} source_window_start_100ns=100000000 window_seconds=10 frames=240")),
                "Audio diagnostics lost the final window or counted partial writes twice");
        });
        {
            var endpoint = new Endpoint();
            var diagnostics = new ConcurrentQueue<string>();
            using var stream = new FirstWriteGate();
            await using var sender = new AudioStreamSession(stream, true, () => endpoint, timeout.Token,
                frameDiagnostic: diagnostics.Enqueue);
            endpoint.Capture.Enqueue(new(1, 100_000_000, false, Enumerable.Repeat((byte)42, 1920).ToArray()));
            await stream.Entered.Task.WaitAsync(timeout.Token);
            for (int i = 2; i <= 6; i++)
                endpoint.Capture.Enqueue(new(i, 100_000_000 + (i - 1) * 100_000, false,
                    Enumerable.Repeat((byte)42, 1920).ToArray()));
            await Until(() => endpoint.Capture.IsEmpty);
            await Task.Delay(60, timeout.Token);
            stream.Resume.TrySetResult();
            await Until(() => sender.Packets == 3);
            await sender.DisposeAsync();
            Check(stream.Writes == 3, "Each audio packet must use a single stream write");
            Check(diagnostics.Contains(
                "audio_frames stage=send_queue_dropped source_window_start_100ns=100000000 window_seconds=10 frames=1440"),
                "A blocked write did not account for the three old packets evicted from the queue");
            Check(diagnostics.Any(line => line.StartsWith(
                "audio_write source_window_start_100ns=100000000 window_seconds=10 attempts=3 failed=0 ") &&
                line.EndsWith("writes_ge_20ms=1 writes_ge_50ms=1")),
                "The blocked write did not appear in the corresponding write-duration window");
        }
        if (SystemAudioOpus.IsPackaged)
        {
            await WithPair(async (writer, _) =>
            {
                var capture = new Endpoint();
                using var carrier = new AudioCarrier();
                var path = new OpusAudioDatagrams(carrier, 1200, "audio-adaptation");
                await using var sender = new AudioStreamSession(writer, true, () => capture, timeout.Token,
                    opusBitrate: SystemAudioFormat.ParseBitrate(SystemAudioFormat.AutomaticOffer), datagrams: path);
                var controller = new QuicBitrateController();
                ulong sent = 100, lost = 0;
                controller.Observe(new QuicSendStatistics(sent, lost));
                long sequence = 0;
                async Task Window(ulong losses, int expectedBitrate, int expectedLoss)
                {
                    sent += 100;
                    lost += losses;
                    controller.Observe(new QuicSendStatistics(sent, lost));
                    Check(controller.AudioBitrate == expectedBitrate && controller.AudioLossPercent == expectedLoss,
                        $"Unexpected Opus adaptation for {losses}% loss");
                    sender.SetOpusBitrate(controller.AudioBitrate);
                    sender.SetOpusLossPercent(controller.AudioLossPercent);
                    capture.Capture.Enqueue(new(++sequence, sequence * 200_000, false,
                        Enumerable.Repeat((byte)42, SystemAudioFormat.PcmBytes).ToArray()));
                    await Until(() => sender.Packets == sequence || sender.Completion.IsCompleted);
                    Check(sender.Packets == sequence && sender.Failure is null, "Opus transport failed during adaptation");
                }
                await Window(0, 128_000, 0);
                await Window(2, 64_000, 2);
                await Window(8, 48_000, 8);
                await Window(10, 32_000, 10);
                await Window(40, 32_000, 30);
                await Window(0, 64_000, 26);
                for (int i = 0; i < 4; i++) await Window(0, 64_000, 0);
                await Window(0, 128_000, 0);
                void Reject(Action action)
                {
                    try { action(); }
                    catch (ArgumentOutOfRangeException) { checks++; return; }
                    throw new IOException("Out-of-policy Opus setting accepted");
                }
                sender.SetOpusBitrate(256_000);
                Reject(() => sender.SetOpusBitrate(31_999));
                Reject(() => sender.SetOpusBitrate(256_001));
                Reject(() => sender.SetOpusLossPercent(-1));
                Reject(() => sender.SetOpusLossPercent(31));
                Console.WriteLine($"PASS automatic Opus datagram bitrate, loss and recovery ({sequence} encoded packets)");
            });
        }
        else Console.WriteLine("SKIP automatic Opus datagram adaptation (opus.dll unavailable)");
        Console.WriteLine($"PASS {checks} audio stream contracts including four-stage accounting and blocked-write queue eviction; synthetic endpoints, no physical sound claim");
    }
}
