using RelaxDesk.Core.Audio;

namespace RelaxDesk.Windows.Audio;

public sealed class MicrophoneOpusEncoder : IDisposable
{
    public static bool IsPackaged => OpusNative.IsPackaged;
    private readonly OpusEncoder _encoder = new(MicrophoneProtocol.SampleRate, 1, 2048);

    public MicrophoneOpusEncoder(int bitrate = MicrophoneProtocol.DefaultBitrate)
    {
        try { SetBitrate(bitrate); }
        catch { _encoder.Dispose(); throw; }
    }

    public void SetBitrate(int bitrate)
    {
        if (bitrate is < 6000 or > 128000) throw new ArgumentOutOfRangeException(nameof(bitrate));
        _encoder.SetBitrate(bitrate);
    }

    internal void Reset() => _encoder.Reset();

    public byte[] Encode(ReadOnlySpan<short> samples)
    {
        if (samples.Length != MicrophoneProtocol.SamplesPerFrame)
            throw new ArgumentException("Expected one 20 ms mono frame", nameof(samples));
        Span<byte> encoded = stackalloc byte[MicrophoneProtocol.MaximumPacketBytes];
        return encoded[.._encoder.Encode(samples, encoded)].ToArray();
    }

    public void Dispose() => _encoder.Dispose();
}

public sealed class MicrophoneOpusDecoder : IDisposable
{
    private readonly OpusDecoder _decoder = new(MicrophoneProtocol.SampleRate, 1);

    public void Reset() => _decoder.Reset();

    public void Decode(ReadOnlySpan<byte> packet, Span<short> output)
    {
        if (output.Length != MicrophoneProtocol.SamplesPerFrame || packet.Length > MicrophoneProtocol.MaximumPacketBytes)
            throw new ArgumentException("Invalid Opus microphone buffers");
        _decoder.Decode(packet, output);
    }

    public void Dispose() => _decoder.Dispose();
}
