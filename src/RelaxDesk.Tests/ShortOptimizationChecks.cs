using RelaxDesk.Core.Connection;
using System.Net;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Media;

namespace RelaxDesk.Tests;

internal static class ShortOptimizationChecks
{
    public static async Task<int> Run(bool report = false)
    {
        int count = 0;
        void Check(bool condition)
        {
            if (!condition) throw new InvalidOperationException($"Short optimization check {count + 1} failed");
            count++;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var backup = IPAddress.Parse("127.0.0.2");
        bool canceled = false;
        using var winner = await DirectTcpSessionTransport.RaceFamilies(
            [[IPAddress.Loopback, backup]], async (addresses, token) =>
            {
                if (addresses[0].Equals(backup)) return new MemoryStream();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { canceled = token.IsCancellationRequested; }
                throw new InvalidOperationException();
            }, deadline.Token);
        Check(canceled && winner.CanRead);

        using var abort = new CancellationTokenSource();
        var late = new MemoryStream();
        try
        {
            await DirectTcpSessionTransport.RaceFamilies([[IPAddress.Loopback, backup]], (_, _) =>
            {
                abort.Cancel();
                return Task.FromResult(late);
            }, abort.Token);
            throw new InvalidOperationException("Canceled dial retained a stream");
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested) { Check(!late.CanRead); }

        var cache = new ApprovedDirectPathCache();
        var generation = cache.Read(Guid.Empty, "").Generation;
        var old = cache.GenerationEnd(generation);
        cache.ObserveNetwork(1);
        Check(old.IsCancellationRequested && cache.GenerationEnd(generation).IsCancellationRequested);
        Check(!cache.GenerationEnd(cache.Read(Guid.Empty, "").Generation).IsCancellationRequested);

        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new SessionWorkers(new FirstSessionFailure(), deadline.Token);
        workers.Add("capture-encode", finish.Task);
        workers.Add("clipboard-send", Task.CompletedTask);
        Check((await workers.FirstCompleted()).Name == "clipboard-send");
        finish.SetResult();
        await workers.Join();

        var queue = new LatestQueue<int>(1);
        queue.Write(42);
        var waiting = Task.Run(() => queue.WaitForSpace(1, 5000));
        await Task.Delay(25);
        Check(!waiting.IsCompleted && await queue.Read(deadline.Token) == 42);
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
        Check(queue.Depth == 0 && queue.Dropped == 0);

        foreach (var (metadata, payload, writes) in new[] { (0, 1, 1), (24, 4000, 1), (24, 4001, 1), (5000, 32, 1), (0, 65536, 1), (24, 300_000, 2) })
        {
            var frame = new MediaFrame(MediaCodec.H264, 1, 0, 640, 480, true, true, 0, 0,
                new byte[metadata], new byte[payload]);
            Random.Shared.NextBytes(frame.Data);
            Random.Shared.NextBytes(frame.Metadata);
            using var expected = new MemoryStream();
            using var actual = new CountingWireStream();
            await Baseline(expected, frame);
            await MediaProtocol.Write(actual, frame);
            Check(actual.Writes == writes && actual.ToArray().SequenceEqual(expected.ToArray()));
            actual.Position = 0;
            var decoded = await MediaProtocol.Read(actual);
            Check(decoded.Metadata.SequenceEqual(frame.Metadata) && decoded.Data.SequenceEqual(frame.Data));
            if (report && metadata == 24) Compare(frame);
        }
        if (report && LibjuiceIceVideoPath.Available)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var a = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, null, null, 3478, "127.0.0.1");
            using var b = new LibjuiceIceVideoPath(AddressFamilyPreference.PreferIPv6, null, null, 3478, "127.0.0.1");
            var descriptions = await Task.WhenAll(a.Gather(stop.Token), b.Gather(stop.Token));
            var result = await Task.WhenAll(a.Nominate(descriptions[1]!, stop.Token), b.Nominate(descriptions[0]!, stop.Token));
            Check(result.All(value => value));
            Console.WriteLine("PASS ICE loopback nomination");
        }
        if (report) Console.WriteLine($"PASS {count} short optimization checks");
        return count;
    }

    private static async Task Baseline(Stream stream, MediaFrame frame)
    {
        byte[] header = new byte[MediaProtocol.HeaderSize];
        MediaProtocol.WriteHeader(frame, header);
        await stream.WriteAsync(header);
        if (frame.Metadata.Length > 0) await stream.WriteAsync(frame.Metadata);
        await stream.WriteAsync(frame.Data);
    }

    private static void Compare(MediaFrame frame)
    {
        using var sink = new CountingWireStream();
        foreach (bool packed in new[] { false, true })
        {
            void Send()
            {
                sink.Position = 0;
                (packed ? MediaProtocol.Write(sink, frame) : Baseline(sink, frame)).GetAwaiter().GetResult();
            }
            for (int i = 0; i < 200; i++) Send();
            int writes = sink.Writes;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) Send();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"payload={frame.Data.Length} packed={packed} writes={sink.Writes - writes} allocated={allocated}");
        }
    }
}
