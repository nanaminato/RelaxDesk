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
        // One media frame per 20 ms. Pause the consumer without stopping ingress,
        // then keep both clocks running to detect permanent concealment loops.
        foreach (var (loss, jitter) in new[] { (0, 0), (3, 15), (10, 65) })
        {
            time.Now = 0;
            receiver = new OpusAudioDatagrams(carrier, budget, ticket, time);
            var random = new Random(517);
            using var encoder = SystemAudioOpus.IsPackaged ? new OpusEncoder(48000, 2, 2049) : null;
            using var decoder = SystemAudioOpus.IsPackaged ? new SystemAudioOpusReceiver() : null;
            encoder?.SetBitrate(64000);
            encoder?.SetLossPercent(loss);
            short[] tone = new short[1920];
            for (int i = 0; i < tone.Length; i++)
                tone[i] = (short)(10000 * Math.Sin(2 * Math.PI * (i / 2) / 48));
            var encoded = new byte[1501][];
            byte[] buffer = new byte[sender.MaximumPayloadBytes];
            var arrivals = new List<(int At, int Sequence)>();
            for (int seq = 1; seq <= 1500; seq++)
            {
                encoded[seq] = encoder is null ? audio : buffer[..encoder.Encode(tone, buffer)];
                if (seq > 25 && (seq * 37 % 100 < loss || loss > 0 && seq is >= 470 and <= 475)) continue;
                arrivals.Add((seq * 20 + random.Next(jitter + 1), seq));
            }
            arrivals.Sort();
            int index = 0, real = 0, consecutive = 0, longest = 0, tail = 0, audibleTail = 0;
            long lastSequence = 0;
            for (time.Now = 0; time.Now <= 30200; time.Now++)
            {
                while (index < arrivals.Count && arrivals[index].At == time.Now)
                {
                    int seq = arrivals[index++].Sequence;
                    await sender.Send(encoded[seq], seq, seq * 200_000L, seq == 1, default);
                    Check(receiver.Dispatch(carrier.Last));
                }
                if (time.Now is >= 400 and < 600 or >= 15000 and < 15200) continue;
                if (!receiver.TryTake(time.Now, out var p)) continue;
                Check(p.Sequence > lastSequence);
                lastSequence = p.Sequence;
                var frame = decoder?.DecodeDatagram(receiver, p).Frame;
                if (frame is not null && p.Payload.Length > 0 && time.Now >= 29000 &&
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(frame.Data).ContainsAnyExceptInRange((short)-500, (short)500))
                    audibleTail++;
                if (p.Payload.Length == 0) longest = Math.Max(longest, ++consecutive);
                else
                {
                    consecutive = 0;
                    real++;
                    if (time.Now >= 29000) tail++;
                }
            }
            var stats = receiver.ReadStatistics();
            Console.WriteLine($"Audio replay loss={loss}% jitter=0..{jitter}ms delivered={index} real={real} longest_conceal={longest} tail={tail} missing={stats.Lost} expired={stats.Expired}");
            Check(real >= index * 0.9 && longest <= 3 && tail >= 35);
            Check(loss != 0 || stats.Lost == 0 && stats.Expired > 0);
            Check(stats.Resyncs >= 2 && stats.Evicted > 0);
            if (decoder is not null)
            {
                Check(stats.Decoded == real && audibleTail >= 35);
                Console.WriteLine($"Opus decoded={stats.Decoded} PLC={stats.Plc} FEC={stats.Fec} tail_with_signal={audibleTail} resyncs={stats.Resyncs}");
            }
        }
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
