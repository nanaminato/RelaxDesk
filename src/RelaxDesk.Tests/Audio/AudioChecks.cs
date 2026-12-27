using System.Buffers.Binary;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Tests.Audio;

internal static class AudioChecks
{
    internal static async Task<int> Run()
    {
        int count=0;void Check(bool result){if(!result)throw new InvalidDataException("Audio contract failed");count++;}
        async Task Reject(byte[] bytes){try{await AudioProtocol.Read(new MemoryStream(bytes));throw new Exception("Malformed audio accepted");}catch(Exception e)when(e is InvalidDataException or EndOfStreamException){count++;}}
        var sample=new AudioFrame(1,100,true,new byte[1920]);BinaryPrimitives.WriteInt16LittleEndian(sample.Data,short.MinValue);BinaryPrimitives.WriteInt16LittleEndian(sample.Data.AsSpan(2),short.MaxValue);
        using var wire=new MemoryStream();await AudioProtocol.Write(wire,sample);byte[] encoded=wire.ToArray();wire.Position=0;var decoded=await AudioProtocol.Read(wire);
        Check(decoded.Sequence==1&&decoded.Timestamp100Ns==100&&decoded.Discontinuity&&decoded.Data.SequenceEqual(sample.Data)&&decoded.Frames==480);
        foreach(int offset in new[]{0,4,6,15,23,24,28,32,39}){var bad=(byte[])encoded.Clone();bad[offset]=0xFF;await Reject(bad);}
        for(int length=0;length<AudioProtocol.HeaderSize;length++)await Reject(encoded[..length]);
        await Reject(encoded[..^1]);
        foreach(int bytes in new[]{0,1,3,AudioProtocol.MaximumFrames*4+4})
        {
            try{await AudioProtocol.Write(Stream.Null,new(1,0,false,new byte[bytes]));throw new Exception("Invalid PCM accepted");}catch(InvalidDataException){count++;}
        }
        var half=AudioProtocol.Gain(sample.Data,0.5,false);Check(BinaryPrimitives.ReadInt16LittleEndian(half)==-16384&&BinaryPrimitives.ReadInt16LittleEndian(half.AsSpan(2))==16384);
        Check(AudioProtocol.Gain(sample.Data,1,false).SequenceEqual(sample.Data));Check(AudioProtocol.Gain(sample.Data,1,true).All(value=>value==0));Check(AudioProtocol.Gain(sample.Data,0,false).All(value=>value==0));
        Check(AudioProtocol.IsUnityGain(double.BitDecrement(1)) && !AudioProtocol.IsUnityGain(double.BitIncrement(1)));
        Check(AudioProtocol.Gain(sample.Data,double.BitDecrement(1),false).SequenceEqual(sample.Data));
        Check(AudioProtocol.IsSilent(AudioProtocol.Gain(sample.Data,double.Epsilon,false)));
        Check(!AudioProtocol.IsUnityGain(0.9999) && !AudioProtocol.Gain(sample.Data,0.9999,false).SequenceEqual(sample.Data));
        Check(BinaryPrimitives.ReadInt16LittleEndian(AudioProtocol.Gain(sample.Data,0.0001,false)) == -3);
        Check(!AudioProtocol.IsSilent(sample.Data)&&AudioProtocol.IsSilent(new byte[1920])&&AudioProtocol.IsSilent([]));
        foreach(double gain in new[]{-1,1.01,double.NaN,double.PositiveInfinity}){try{AudioProtocol.Gain(sample.Data,gain,false);throw new Exception("Invalid gain accepted");}catch(ArgumentException){count++;}}
        var buffer=new AudioJitterBuffer();for(int i=1;i<=100;i++)buffer.Push(sample with{Sequence=i,Timestamp100Ns=i,Discontinuity=false});
        Check(buffer.BufferedFrames==9600&&buffer.Dropped==80);Check(buffer.TryTake(out var oldest)&&oldest!.Sequence==81);
        try{buffer.Push(sample);throw new Exception("Audio replay accepted");}catch(InvalidDataException){count++;}
        try{buffer.Push(sample with{Sequence=101,Timestamp100Ns=0,Discontinuity=false});throw new Exception("Timestamp regression accepted");}catch(InvalidDataException){count++;}
        buffer.Push(sample with{Sequence=101,Timestamp100Ns=0,Discontinuity=true});Check(buffer.BufferedFrames==480);
        Check(buffer.DiscontinuitySequence==101);
        buffer.Flush();Check(buffer.BufferedFrames==0&&!buffer.TryTake(out _));
        Check(buffer.DiscontinuitySequence==101);
        try{buffer.Push(sample with{Sequence=101});throw new Exception("Flush reset replay state");}catch(InvalidDataException){count++;}
        Check(new AudioJitterBuffer().BufferedFrames==0);
        Check(new AudioJitterBuffer().DiscontinuitySequence==0);
        var clock = new AudioPlaybackClock();
        clock.Presented(1_000_000, 1_000_000);
        Check(clock.Decide(2_000_000, 1_000_000) == AudioTiming.Wait);
        clock.SetVideoPaused(true);
        clock.Presented(2_000_000, 2_000_000);
        Check(clock.Decide(100_000_000, 2_000_000) == AudioTiming.Play);
        Check(clock.EstimateSubmissionSkewMs(100_000_000, 2_000_000) is null);
        clock.SetVideoPaused(false);
        Check(clock.Decide(101_000_000, 3_000_000) == AudioTiming.Play);
        clock.Presented(101_000_000, 3_000_000);
        Check(clock.Decide(102_000_000, 3_000_000) == AudioTiming.Wait);
        Check(clock.EstimateSubmissionSkewMs(101_000_000, 3_000_000) == 0);
        count += await CheckOpusStream();
        return count;
    }

    private static async Task<int> CheckOpusStream()
    {
        int assertions = 0;
        void Check(bool valid)
        {
            if (!valid) throw new InvalidDataException("Opus audio stream contract failed");
            assertions++;
        }

        var writer = new OpusAudioStream();
        writer.Payload.Span[..3].Fill(0x42);
        using var stream = new MemoryStream();
        await writer.Write(stream, 3, 1, 100, true, default);
        byte[] packet = stream.ToArray();
        var reader = new OpusAudioStream();
        stream.Position = 0;
        var header = await reader.Read(stream, default);
        Check(header == (3, 1L, 100L, true));
        Check(reader.Payload.Span[..3].SequenceEqual(new byte[] { 0x42, 0x42, 0x42 }));

        async Task Reject(OpusAudioStream protocol, byte[] input)
        {
            try
            {
                await protocol.Read(new MemoryStream(input), default);
                throw new Exception("Invalid Opus stream packet accepted");
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
            {
                assertions++;
            }
        }

        await Reject(reader, packet); // Replay across a discontinuity.
        await Reject(new(), packet[..^1]);
        foreach (int index in new[] { 0, 11, 19, 21, 22 })
        {
            byte[] invalid = (byte[])packet.Clone();
            invalid[index] = 0xff;
            await Reject(new(), invalid);
        }
        byte[] skipped = (byte[])packet.Clone();
        skipped[4] = 3;
        skipped[22] = 0;
        await Reject(reader, skipped);
        byte[] regressed = (byte[])packet.Clone();
        regressed[4] = 2;
        regressed[12] = 99;
        regressed[22] = 0;
        await Reject(reader, regressed);
        Check(SystemAudioFormat.ParseBitrate(SystemAudioFormat.Offer(SystemAudioQuality.Automatic)) == 128_000);
        Check(SystemAudioFormat.ParseBitrate(SystemAudioFormat.Offer(SystemAudioQuality.DataSaver)) == 64_000);
        Check(SystemAudioFormat.ParseBitrate(SystemAudioFormat.Offer(SystemAudioQuality.High)) == 256_000);
        Check(SystemAudioFormat.Offer(SystemAudioQuality.Lossless) is null);
        // Lower runtime targets do not introduce new handshake formats.
        Check(SystemAudioFormat.ParseBitrate("audio-opus-stereo-20ms-v1-32") == 0);
        Check(SystemAudioFormat.ParseBitrate("audio-opus-stereo-20ms-v1-48") == 0);
        for (int loss = 0; loss <= 100; loss++)
        {
            var controller = new QuicBitrateController();
            controller.Observe(new QuicSendStatistics(100, 0));
            controller.Observe(new QuicSendStatistics(200, (ulong)loss));
            int expected = loss >= 10 ? 32_000 : loss >= 5 ? 48_000 : loss >= 2 ? 64_000 : 128_000;
            Check(controller.AudioBitrate == expected &&
                expected is >= SystemAudioFormat.MinimumOpusBitrate and <= SystemAudioFormat.MaximumOpusBitrate);
            Check(controller.AudioLossPercent is >= 0 and <= SystemAudioFormat.MaximumOpusLossPercent);
            if (loss >= 30) Check(controller.AudioLossPercent == 30);
        }
        return assertions;
    }
}
