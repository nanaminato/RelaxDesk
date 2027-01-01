using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RelaxDesk.Core.Audio;

public static class SystemAudioOpus
{
    public static bool IsPackaged => OpusNative.IsPackaged;
}

internal sealed class SystemAudioOpusSender : IDisposable
{
    private readonly OpusEncoder _encoder = new(AudioProtocol.Rate, AudioProtocol.Channels, 2049); // OPUS_APPLICATION_AUDIO
    private readonly OpusAudioStream _wire = new();
    private readonly byte[] _pcm = new byte[SystemAudioFormat.PcmBytes];
    private int _filled, _bitrate, _lossPercent, _consecutiveDatagramDrops;
    private long _sequence, _timestamp;
    private bool _discontinuity = true;

    public void Reset()
    {
        _encoder.Reset();
        _filled = 0;
        _discontinuity = true;
    }

    // The source WASAPI period can differ from the negotiated codec duration.
    public async Task Send(Stream stream, AudioFrame source, bool boundary, int targetBitrate,
        Action<long, int> sent, CancellationToken ct, OpusAudioDatagrams? datagrams = null, int targetLossPercent = 0,
        Action<long, TimeSpan, bool>? reportWrite = null)
    {
        AudioProtocol.Validate(source);
        if (boundary) Reset();
        if (_bitrate != targetBitrate)
        {
            _encoder.SetBitrate(targetBitrate);
            _bitrate = targetBitrate;
        }

        if (targetLossPercent != _lossPercent)
        {
            _encoder.SetLossPercent(targetLossPercent);
            _lossPercent = targetLossPercent;
        }

        int offset = 0;
        while (offset < source.Data.Length)
        {
            if (_filled == 0)
                _timestamp = source.Timestamp100Ns + (long)(offset / AudioProtocol.FrameBytes) * 10_000_000 / AudioProtocol.Rate;
            int bytes = Math.Min(_pcm.Length - _filled, source.Data.Length - offset);
            source.Data.AsSpan(offset, bytes).CopyTo(_pcm.AsSpan(_filled));
            _filled += bytes;
            offset += bytes;
            if (_filled != _pcm.Length) continue;

            int limit = datagrams?.MaximumPayloadBytes ?? SystemAudioFormat.MaximumOpusBytes;
            int encoded = _encoder.Encode(MemoryMarshal.Cast<byte, short>(_pcm), _wire.Payload.Span[..limit]);
            _filled = 0;
            _sequence++;
            long started = reportWrite is null ? 0 : Stopwatch.GetTimestamp();
            bool submitted = false;
            try
            {
                if (datagrams is null)
                {
                    await _wire.Write(stream, encoded, _sequence, _timestamp, _discontinuity, ct);
                    submitted = true;
                }
                else submitted = await TrySendDatagram(datagrams, encoded, ct);
            }
            finally
            {
                reportWrite?.Invoke(_timestamp, Stopwatch.GetElapsedTime(started), submitted);
            }
            if (!submitted) continue;
            sent(_timestamp, encoded);
            _discontinuity = false;
        }
    }

    private async ValueTask<bool> TrySendDatagram(OpusAudioDatagrams datagrams, int encoded, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(60));
        try
        {
            await datagrams.Send(_wire.Payload[..encoded], _sequence, _timestamp, _discontinuity, deadline.Token);
            _consecutiveDatagramDrops = 0;
            return true;
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            if (_discontinuity) _encoder.Reset();
            if (++_consecutiveDatagramDrops >= 5)
                throw new IOException("Audio datagram send queue is stalled", error);
            return false;
        }
    }

    public void Dispose() => _encoder.Dispose();
}

public sealed class SystemAudioOpusReceiver : IDisposable
{
    private readonly OpusDecoder _decoder = new(AudioProtocol.Rate, AudioProtocol.Channels);
    private readonly OpusAudioStream _wire = new();

    public async ValueTask<(AudioFrame Frame, int Bytes, bool Fec)> Read(Stream stream, CancellationToken ct, OpusAudioDatagrams? datagrams = null)
    {
        if (datagrams is not null)
        {
            var datagram = await datagrams.Read(ct);
            return DecodeDatagram(datagrams, datagram);
        }
        var packet = await _wire.Read(stream, ct);
        return Decode(packet.Sequence, packet.Timestamp, packet.Discontinuity, _wire.Payload.Span[..packet.Bytes]);
    }

    internal (AudioFrame Frame, int Bytes, bool Fec) DecodeDatagram(OpusAudioDatagrams source, OpusAudioDatagrams.Packet packet)
    {
        var result = Decode(packet.Sequence, packet.Timestamp, packet.Discontinuity, packet.Payload, packet.Repair);
        source.RecordDecode(result.Bytes > 0, result.Fec);
        return result;
    }

    private (AudioFrame Frame, int Bytes, bool Fec) Decode(long sequence, long timestamp, bool discontinuity,
        ReadOnlySpan<byte> payload, byte[]? repair = null)
    {
        if (discontinuity) _decoder.Reset();
        byte[] pcm = new byte[SystemAudioFormat.PcmBytes];
        bool fec = repair is not null && OpusDecoder.HasFec(repair);
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        _decoder.Decode(fec ? repair : payload, samples, fec);
        if (discontinuity)
        {
            const int fadeSamplesPerChannel = AudioProtocol.Rate / 500;
            for (int sample = 0; sample < fadeSamplesPerChannel * AudioProtocol.Channels; sample++)
                samples[sample] = (short)(samples[sample] * (sample / AudioProtocol.Channels) / fadeSamplesPerChannel);
        }
        return (new(sequence, timestamp, discontinuity, pcm), payload.Length, fec);
    }

    public void Dispose() => _decoder.Dispose();
}
