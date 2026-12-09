using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Audio;

internal static class AudioDatagramChecks
{
    private sealed class CaptureCarrier : IQuicDatagrams
    {
        public byte[] Last { get; private set; } = [];
        public Task<int> WaitForBudget(CancellationToken cancellation) => Task.FromResult(512);
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
        {
            Last = data.ToArray();
            return ValueTask.CompletedTask;
        }
        public ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    public static async Task<int> Run()
    {
        const int budget = 512;
        const string ticket = "fixture ticket";
        using var carrier = new CaptureCarrier();
        var time = new Clock();
        var sender = new OpusAudioDatagrams(carrier, budget, ticket, time);
        var receiver = new OpusAudioDatagrams(carrier, budget, ticket, time);
        byte[] audio = [1, 2, 3];
        int assertions = 0;
        void Check(bool valid)
        {
            if (!valid) throw new IOException("Audio datagram contract failed");
            assertions++;
        }
        async Task Send(int sequence, bool boundary = false)
        {
            await sender.Send(audio, sequence, sequence * 200_000L, boundary, default);
            Check(receiver.Dispatch(carrier.Last));
        }

        Check(!receiver.Dispatch("RDF1"u8));
        await Send(2);
        time.Now = 10;
        await Send(1, boundary: true);
        Check(receiver.Dispatch(carrier.Last));
        Check(receiver.ReadStatistics().Duplicate == 1 && receiver.ReadStatistics().Reordered == 1);
        Check(!receiver.TryTake(19, out _));
        Check(receiver.TryTake(40, out var first) && first.Sequence == 1 && first.Discontinuity);
        Check(receiver.TryTake(60, out var second) && second.Sequence == 2 && !second.Discontinuity);
        Check(receiver.Dispatch(carrier.Last));
        Check(receiver.ReadStatistics().Expired == 1);
        var foreign = new OpusAudioDatagrams(carrier, budget, "another stream", time);
        Check(foreign.Dispatch(carrier.Last) && foreign.ReadStatistics().BufferedMs == 0);
        Check(receiver.Dispatch([.. carrier.Last, .. new byte[budget]]) && receiver.ReadStatistics().BufferedMs == 0);
        try
        {
            await sender.Send(new byte[sender.MaximumPayloadBytes + 1], 1, 0, false, default);
            throw new Exception("Oversized send accepted");
        }
        catch (InvalidDataException) { assertions++; }

        time.Now = 70;
        await Send(4);
        Check(receiver.TryTake(80, out var gap) && gap.Sequence == 3 && gap.Payload.Length == 0);
        Check(receiver.TryTake(100, out var next) && next.Sequence == 4 && next.Payload.Length == audio.Length);
        time.Now = 450;
        await Send(5, boundary: true);
        Check(!receiver.TryTake(450, out _));
        Check(receiver.TryTake(500, out var resumed) && resumed.Discontinuity && resumed.Sequence == 5);
        Check(receiver.ReadStatistics().Lost == 1);
        receiver.Retire();
        Check(receiver.Dispatch(carrier.Last) && receiver.ReadStatistics().BufferedMs == 0);

        foreach (int lossPercent in new[] { 1, 3, 5, 10 })
        {
            time.Now = 0;
            receiver = new OpusAudioDatagrams(carrier, budget, ticket, time);
            int expectedLoss = 0, plc = 0, recovered = 0;
            for (int sequence = 1; sequence <= 102; sequence++)
            {
                time.Now = sequence * 20;
                bool lost = sequence > 1 && sequence <= 101 && (sequence * 37 % 100) < lossPercent;
                if (lost) expectedLoss++;
                else await Send(sequence, boundary: sequence == 1);

                if (receiver.TryTake(time.Now, out var played))
                {
                    if (played.Payload.Length == 0) plc++;
                    else recovered++;
                }
            }
            for (int i = 1; i <= 5; i++)
                if (receiver.TryTake(time.Now + i * 20, out var played) && played.Payload.Length != 0) recovered++;

            Check(expectedLoss == lossPercent && plc == lossPercent && recovered + plc == 102);
            Check(receiver.ReadStatistics().Lost == lossPercent);
            Console.WriteLine($"PASS audio Datagram simulated packet loss {lossPercent}% with {plc} PLC frames");
        }
        time.Now = 0;
        receiver = new OpusAudioDatagrams(carrier, budget, ticket, time);
        await Send(1, boundary: true);
        Check(receiver.TryTake(40, out _));
        time.Now = 49;
        await Send(7);
        Check(receiver.TryTake(60, out var afterBurst) && afterBurst.Sequence == 7 && afterBurst.Discontinuity);
        Check(receiver.ReadStatistics().Lost == 5);
        time.Now = 100;
        await Send(8);
        Check(!receiver.TryTake(301, out _) && receiver.ReadStatistics().Expired == 1);

        receiver = new OpusAudioDatagrams(carrier, budget, ticket, time);
        for (int sequence = 1; sequence <= 26; sequence++)
        {
            time.Now = sequence * 80 - (sequence % 2) * 30;
            await Send(sequence, boundary: sequence == 1);
        }
        var highJitter = receiver.ReadStatistics();
        Check(highJitter.TargetMs > 40 && highJitter.TargetMs <= 120 && highJitter.BufferedMs == 200);
        Console.WriteLine("PASS audio Datagram burst recovery, adaptive jitter target and bounded expiry");
        var oldPath = new OpusAudioDatagrams(carrier, budget, ticket, time);
        var newPath = oldPath.CreateGeneration("fresh ticket");
        oldPath.RouteTo(newPath);
        oldPath.Retire();
        await sender.Send(audio, 27, 5_400_000, false, default);
        Check(oldPath.Dispatch(carrier.Last) && newPath.ReadStatistics().BufferedMs == 0);
        await newPath.SendProbe(1, default);
        Check(carrier.Last.Length == budget && oldPath.Dispatch(carrier.Last));
        await newPath.WaitForProbe(1, default);
        Check(newPath.ReadStatistics().BufferedMs == 0);
        Check(AudioRecoveryProtocol.UpgradeDelay(0).TotalSeconds == 15 &&
              AudioRecoveryProtocol.UpgradeDelay(1).TotalSeconds == 30 &&
              AudioRecoveryProtocol.UpgradeDelay(20).TotalSeconds == 60);
        return assertions;
    }
}