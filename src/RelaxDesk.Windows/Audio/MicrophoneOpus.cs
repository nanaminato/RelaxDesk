using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

// This binding targets the Windows x64 libopus C ABI. Codec state is owned by
// the audio worker and never constructed before a caller starts capture.
public sealed class MicrophoneOpusEncoder : IDisposable
{
    public static bool IsPackaged => RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "opus.dll"));

    readonly OpusHandle encoder;

    public MicrophoneOpusEncoder(int bitrate = MicrophoneProtocol.DefaultBitrate)
    {
        encoder = OpusNative.Open(encode: true);
        try { SetBitrate(bitrate); }
        catch { encoder.Dispose(); throw; }
    }

    public void SetBitrate(int bitrate)
    {
        if (bitrate is < 6000 or > 128000) throw new ArgumentOutOfRangeException(nameof(bitrate));
        OpusNative.Check(OpusNative.SetBitrate(encoder, 4002, bitrate));
    }

    internal void Reset() => OpusNative.Check(OpusNative.ResetEncoder(encoder, 4028)); // OPUS_RESET_STATE

    public byte[] Encode(ReadOnlySpan<short> samples)
    {
        if (samples.Length != MicrophoneProtocol.SamplesPerFrame)
            throw new ArgumentException("Expected one 20 ms mono frame", nameof(samples));
        Span<byte> encoded = stackalloc byte[MicrophoneProtocol.MaximumPacketBytes];
        unsafe
        {
            fixed (short* input = samples)
            fixed (byte* output = encoded)
            {
                int length = OpusNative.Encode(encoder, input, samples.Length, output, encoded.Length);
                OpusNative.Check(length);
                return encoded[..length].ToArray();
            }
        }
    }

    public void Dispose() => encoder.Dispose();
}

public sealed class MicrophoneOpusDecoder : IDisposable
{
    readonly OpusHandle decoder = OpusNative.Open(encode: false);

    public void Reset() => OpusNative.Check(OpusNative.ResetDecoder(decoder, 4028)); // OPUS_RESET_STATE

    // An empty packet requests one frame of Opus packet loss concealment.
    public unsafe void Decode(ReadOnlySpan<byte> packet, Span<short> output)
    {
        if (output.Length != MicrophoneProtocol.SamplesPerFrame || packet.Length > MicrophoneProtocol.MaximumPacketBytes)
            throw new ArgumentException("Invalid Opus microphone buffers");
        fixed (byte* input = packet)
        fixed (short* samples = output)
        {
            // Check sample count before mutating the decoder state.
            if (!packet.IsEmpty && OpusNative.SampleCount(input, packet.Length, MicrophoneProtocol.SampleRate) != output.Length)
                throw new InvalidDataException("Unexpected Opus microphone packet duration");
            int count = OpusNative.Decode(decoder, input, packet.Length, samples, output.Length, 0);
            if (count != output.Length) throw new InvalidDataException("Invalid Opus microphone packet");
        }
    }

    public void Dispose() => decoder.Dispose();
}

internal sealed class OpusHandle(bool encode) : SafeHandleZeroOrMinusOneIsInvalid(true)
{
    public static OpusHandle Own(nint value, bool encode)
    {
        var handle = new OpusHandle(encode);
        handle.SetHandle(value);
        return handle;
    }

    protected override bool ReleaseHandle()
    {
        if (encode) OpusNative.DestroyEncoder(handle);
        else OpusNative.DestroyDecoder(handle);
        return true;
    }
}

internal static unsafe class OpusNative
{
    const string Library = "opus.dll";
    const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory;

    public static OpusHandle Open(bool encode)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Microphone Opus binding requires Windows x64");
        int error;
        nint result = encode ? CreateEncoder(MicrophoneProtocol.SampleRate, 1, 2048, out error) :
            CreateDecoder(MicrophoneProtocol.SampleRate, 1, out error);
        Check(error);
        if (result == 0) throw new IOException("Opus allocation failed");
        return OpusHandle.Own(result, encode);
    }

    public static void Check(int code)
    {
        if (code < 0) throw new IOException($"Opus microphone codec error {code}");
    }

    [DllImport(Library, EntryPoint = "opus_encoder_create", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    static extern nint CreateEncoder(int rate, int channels, int application, out int error);

    [DllImport(Library, EntryPoint = "opus_decoder_create", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    static extern nint CreateDecoder(int rate, int channels, out int error);

    [DllImport(Library, EntryPoint = "opus_encoder_ctl", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int SetBitrate(OpusHandle encoder, int request, int bitrate);

    [DllImport(Library, EntryPoint = "opus_encoder_ctl", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int ResetEncoder(OpusHandle encoder, int request);

    [DllImport(Library, EntryPoint = "opus_decoder_ctl", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int ResetDecoder(OpusHandle decoder, int request);

    [DllImport(Library, EntryPoint = "opus_encode", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int Encode(OpusHandle encoder, short* pcm, int samples, byte* output, int maximum);

    [DllImport(Library, EntryPoint = "opus_decode", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int Decode(OpusHandle decoder, byte* payload, int length, short* pcm, int samples, int fec);

    [DllImport(Library, EntryPoint = "opus_packet_get_nb_samples", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int SampleCount(byte* payload, int length, int rate);

    [DllImport(Library, EntryPoint = "opus_encoder_destroy", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern void DestroyEncoder(nint encoder);

    [DllImport(Library, EntryPoint = "opus_decoder_destroy", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern void DestroyDecoder(nint decoder);
}
