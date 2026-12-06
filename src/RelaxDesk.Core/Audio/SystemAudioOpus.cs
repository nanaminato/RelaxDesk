using System.Diagnostics;
using System.Runtime.InteropServices;
using RelaxDesk.Core;

namespace RelaxDesk.Core;

public static class SystemAudioOpus
{
    public static bool IsPackaged => OpusNative.IsPackaged;
}

internal sealed class SystemAudioOpusSender : IDisposable
{
    readonly OpusEncoder encoder = new(AudioProtocol.Rate, AudioProtocol.Channels, 2049); // OPUS_APPLICATION_AUDIO
    readonly OpusAudioStream wire = new();
    readonly byte[] pcm = new byte[SystemAudioFormat.PcmBytes];
    int filled, bitrate, lossPercent, consecutiveDatagramDrops;
    long sequence, timestamp;
    bool discontinuity = true;

    public void Reset()
    {
        encoder.Reset();
        filled = 0;
        discontinuity = true;
    }

    // The source WASAPI period can differ from the negotiated codec duration.
    public async Task Send(Stream stream, AudioFrame source, bool boundary, int targetBitrate,
        Action<long, int> sent, CancellationToken ct, OpusAudioDatagrams? datagrams = null, int targetLossPercent = 0,
        Action<long, TimeSpan, bool>? reportWrite = null)
    {
        AudioProtocol.Validate(source);
        if (boundary) Reset();
        if (bitrate != targetBitrate)
        {
            encoder.SetBitrate(targetBitrate);
            bitrate = targetBitrate;
        }

        if (targetLossPercent != lossPercent)
        {
            encoder.SetLossPercent(targetLossPercent);
            lossPercent = targetLossPercent;
        }

        int offset = 0;
        while (offset < source.Data.Length)
        {
            if (filled == 0)
                timestamp = source.Timestamp100ns + (long)(offset / AudioProtocol.FrameBytes) * 10_000_000 / AudioProtocol.Rate;
            int bytes = Math.Min(pcm.Length - filled, source.Data.Length - offset);
            source.Data.AsSpan(offset, bytes).CopyTo(pcm.AsSpan(filled));
            filled += bytes;
            offset += bytes;
            if (filled != pcm.Length) continue;

            int limit = datagrams?.MaximumPayloadBytes ?? SystemAudioFormat.MaximumOpusBytes;
            int encoded = encoder.Encode(MemoryMarshal.Cast<byte, short>(pcm), wire.Payload.Span[..limit]);
            filled = 0;
            sequence++;
            long started = reportWrite is null ? 0 : Stopwatch.GetTimestamp();
            bool submitted = false;
            try
            {
                if (datagrams is null)
                {
                    await wire.Write(stream, encoded, sequence, timestamp, discontinuity, ct);
                    submitted = true;
                }
                else submitted = await TrySendDatagram(datagrams, encoded, ct);
            }
            finally
            {
                reportWrite?.Invoke(timestamp, Stopwatch.GetElapsedTime(started), submitted);
            }
            if (!submitted) continue;
            sent(timestamp, encoded);
            discontinuity = false;
        }
    }

    async ValueTask<bool> TrySendDatagram(OpusAudioDatagrams datagrams, int encoded, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(60));
        try
        {
            await datagrams.Send(wire.Payload[..encoded], sequence, timestamp, discontinuity, deadline.Token);
            consecutiveDatagramDrops = 0;
            return true;
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            if (discontinuity) encoder.Reset();
            if (++consecutiveDatagramDrops >= 5)
                throw new IOException("Audio datagram send queue is stalled", error);
            return false;
        }
    }

    public void Dispose() => encoder.Dispose();
}

public sealed class SystemAudioOpusReceiver : IDisposable
{
    readonly OpusDecoder decoder = new(AudioProtocol.Rate, AudioProtocol.Channels);
    readonly OpusAudioStream wire = new();

    public async ValueTask<(AudioFrame Frame, int Bytes, bool Fec)> Read(Stream stream, CancellationToken ct, OpusAudioDatagrams? datagrams = null)
    {
        if (datagrams is not null)
        {
            var datagram = await datagrams.Read(ct);
            return Decode(datagram.Sequence, datagram.Timestamp, datagram.Discontinuity, datagram.Payload, datagram.Repair);
        }
        var packet = await wire.Read(stream, ct);
        return Decode(packet.Sequence, packet.Timestamp, packet.Discontinuity, wire.Payload.Span[..packet.Bytes]);
    }

    (AudioFrame Frame, int Bytes, bool Fec) Decode(long sequence, long timestamp, bool discontinuity,
        ReadOnlySpan<byte> payload, byte[]? repair = null)
    {
        if (discontinuity) decoder.Reset();
        byte[] pcm = new byte[SystemAudioFormat.PcmBytes];
        bool fec = repair is not null && OpusDecoder.HasFec(repair);
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        decoder.Decode(fec ? repair : payload, samples, fec);
        if (discontinuity)
        {
            const int fadeSamplesPerChannel = AudioProtocol.Rate / 500;
            for (int sample = 0; sample < fadeSamplesPerChannel * AudioProtocol.Channels; sample++)
                samples[sample] = (short)(samples[sample] * (sample / AudioProtocol.Channels) / fadeSamplesPerChannel);
        }
        return (new(sequence, timestamp, discontinuity, pcm), payload.Length, fec);
    }

    public void Dispose() => decoder.Dispose();
}
