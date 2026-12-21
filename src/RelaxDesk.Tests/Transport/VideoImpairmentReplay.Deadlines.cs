using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Transport;

internal static partial class VideoImpairmentReplay
{
    private static async Task<int> CheckDeadlines()
    {
        int checks = 0;
        void Expect(bool value)
        {
            if (!value) throw new IOException($"Reorder deadline check {checks + 1} failed");
            checks++;
        }

        var adaptive = new AdaptiveReorderWindow();
        adaptive.Delivered(100, 900_000_000);
        Expect(adaptive.LimitByTransit(166, 900_660_000, 330_000, 7) == 7);
        Expect(adaptive.LimitByTransit(197, 900_660_000, 330_000, 7) == 2);
        Expect(adaptive.LimitByTransit(200, 900_660_000, 330_000, 7) == 0);
        Expect(adaptive.Budget(0, 10) == 7 && adaptive.Budget(0, 1) == 1);
        adaptive.Observe(1, 2, 7, 7, false);
        adaptive.Observe(2, 2, 107, 7, false);
        Expect(adaptive.Budget(110, 10) == 2);
        adaptive.Late(2, 1, 108);
        Expect(adaptive.Budget(110, 10) == 2);
        adaptive.Late(2, 2, 109);
        Expect(adaptive.Budget(110, 10) == 10);
        for (int i = 0; i < 4; i++) adaptive.Observe(3+i, 1, 200+i*20, 5, false);
        adaptive.Late(6, 1, 280);
        Expect(adaptive.Budget(1259, 10) == 0 && adaptive.Budget(1260, 10) == 4);
        adaptive.Observe(7, 1, 1300, 2, true);
        Expect(adaptive.Budget(1301, 10) == 4 && adaptive.Budget(1301, 0) == 0);
        foreach (string mode in new[] { "silent", "cancel", "new-key", "generation", "legacy", "duplicate", "busy", "no-key", "closed", "adaptive" })
        {
            var clock = new Clock();
            var wire = new Queue<byte[]>();
            using var stop = new CancellationTokenSource();
            int active = 0;
            var writer = new DatagramVideoChannel(Budget, (memory, _) =>
            {
                wire.Enqueue(memory.ToArray());
                return ValueTask.CompletedTask;
            }, _ => throw new InvalidOperationException());
            var reader = new DatagramVideoChannel(Budget, (_, _) => throw new InvalidOperationException(), async ct =>
            {
                Expect(++active == 1);
                try
                {
                    if (wire.TryDequeue(out var packet))
                    {
                        clock.Advance(clock.Now + 1000, ct);
                        return packet;
                    }
                    if (mode == "cancel") await Task.Delay(Timeout.Infinite, ct);
                    if (mode == "closed") throw new ObjectDisposedException("carrier");
                    clock.Advance(clock.Now + 500_000, ct);
                    throw new IOException("Read hung without a packet");
                }
                finally { active--; }
            }, mode != "legacy", mode != "legacy", clock, detectSilence: true)
            {
                AdaptiveReorder = mode == "adaptive",
                ReorderBudget = frame => mode == "busy" || frame.VideoGeneration == 0 ? 0 : 5
            };
            int generation = mode == "legacy" ? 0 : 1;
            var key = new MediaFrame(MediaCodec.H264, 1, 10, 1280, 720, mode != "no-key", true, 0, 0,
                [], new byte[100], generation, generation);
            await writer.Write(key, default);
            Expect((await reader.Read(default)).Sequence == 1);
            await writer.Write(key with { Sequence = 2, Timestamp100Ns = mode == "adaptive" ? 330000 : 20, KeyFrame = false, Data = new byte[2000] }, default);
            var head = wire.Dequeue();
            var tail = wire.Dequeue();
            wire.Enqueue(head);
            await writer.Write(key with { Sequence = 3, Timestamp100Ns = mode == "adaptive" ? 660000 : 30, KeyFrame = false,
                VideoGeneration = mode == "generation" ? 2 : generation }, default);
            if (mode == "new-key") await writer.Write(key with { Sequence = 4, Timestamp100Ns = 40, VideoGeneration = 2 }, default);
            if (mode == "duplicate")
            {
                wire.Enqueue(head);
                await writer.SendHeartbeat(default);
                wire.Enqueue(head);
            }
            var pending = reader.Read(stop.Token);
            if (mode == "cancel")
            {
                Expect(!pending.IsCompleted && active == 1);
                stop.Cancel();
                try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); throw new IOException("Cancellation swallowed"); }
                catch (OperationCanceledException) { Expect(active == 0); }
                continue;
            }
            if (mode == "closed")
            {
                try { await pending; throw new IOException("Closed carrier ignored"); }
                catch (ObjectDisposedException) { Expect(active == 0); }
                continue;
            }
            var result = await pending;
            Expect(active == 0 && result.Sequence == (mode == "new-key" ? 4 : 3));
            Expect(clock.Now == (mode switch { "silent" or "duplicate" or "adaptive" => 8000, "new-key" => 4000, _ => 3000 }));
            Expect(reader.ReadStatistics().ReassemblyDepth == 0);
            wire.Enqueue(tail);
            await writer.Write(key with { Sequence = 5, Timestamp100Ns = 50, VideoGeneration = mode == "legacy" ? 0 : 2 }, default);
            Expect((await reader.Read(default)).Sequence == 5);
        }
        return checks;
    }
}
