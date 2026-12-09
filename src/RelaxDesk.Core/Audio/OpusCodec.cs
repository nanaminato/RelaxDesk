namespace RelaxDesk.Core.Audio;

internal sealed class OpusEncoder(int rate, int channels, int application) : IDisposable
{
    private readonly OpusHandle _handle = OpusNative.Open(true, rate, channels, application);

    public void SetBitrate(int bitrate) => OpusNative.Check(OpusNative.SetEncoderControl(_handle, 4002, bitrate));

    public void SetLossPercent(int percent)
    {
        OpusNative.Check(OpusNative.SetEncoderControl(_handle, 4012, percent > 0 ? 1 : 0)); // OPUS_SET_INBAND_FEC
        OpusNative.Check(OpusNative.SetEncoderControl(_handle, 4014, percent)); // OPUS_SET_PACKET_LOSS_PERC
    }

    public void Reset() => OpusNative.Check(OpusNative.ResetEncoder(_handle, 4028));

    public unsafe int Encode(ReadOnlySpan<short> samples, Span<byte> packet)
    {
        fixed (short* input = samples)
        fixed (byte* output = packet)
        {
            int bytes = OpusNative.Encode(_handle, input, samples.Length / channels, output, packet.Length);
            OpusNative.Check(bytes);
            return bytes;
        }
    }

    public void Dispose() => _handle.Dispose();
}

internal sealed class OpusDecoder(int rate, int channels) : IDisposable
{
    private readonly OpusHandle _handle = OpusNative.Open(false, rate, channels);

    public void Reset() => OpusNative.Check(OpusNative.ResetDecoder(_handle, 4028));

    public unsafe void Decode(ReadOnlySpan<byte> packet, Span<short> output, bool fec = false)
    {
        int frames = output.Length / channels;
        fixed (byte* input = packet)
        fixed (short* samples = output)
        {
            if (!packet.IsEmpty && OpusNative.SampleCount(input, packet.Length, rate) != frames)
                throw new InvalidDataException("Unexpected Opus packet duration");
            if (OpusNative.Decode(_handle, input, packet.Length, samples, frames, fec ? 1 : 0) != frames)
                throw new InvalidDataException("Invalid Opus packet");
        }
    }

    public static unsafe bool HasFec(ReadOnlySpan<byte> packet)
    {
        fixed (byte* input = packet)
            return OpusNative.HasFec(input, packet.Length) == 1;
    }

    public void Dispose() => _handle.Dispose();
}
