using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxDesk.Core.Audio;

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
    internal static bool IsPackaged => Availability.Value;

    private static readonly Lazy<bool> Availability = new(() =>
    {
        if (OperatingSystem.IsWindows())
            return RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
                File.Exists(Path.Combine(AppContext.BaseDirectory, "opus.dll"));
        if (!OperatingSystem.IsAndroid()) return false;
        // Probe with the same P/Invoke loader used for decoding. The Android
        // runtime resolves packaged libraries through its application namespace.
        try { return GetVersion() != 0; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return false; }
    });

    private const string Library = "opus";
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory;

    [DllImport(Library, EntryPoint = "opus_get_version_string", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern nint GetVersion();

    public static OpusHandle Open(bool encode, int rate, int channels, int application = 2048)
    {
        if (!IsPackaged) throw new PlatformNotSupportedException("Packaged Opus library unavailable");
        int error;
        nint result = encode ? CreateEncoder(rate, channels, application, out error) :
            CreateDecoder(rate, channels, out error);
        Check(error);
        if (result == 0) throw new IOException("Opus allocation failed");
        return OpusHandle.Own(result, encode);
    }

    public static void Check(int code)
    {
        if (code < 0) throw new IOException($"Opus codec error {code}");
    }

    [DllImport(Library, EntryPoint = "opus_encoder_create", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern nint CreateEncoder(int rate, int channels, int application, out int error);

    [DllImport(Library, EntryPoint = "opus_decoder_create", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern nint CreateDecoder(int rate, int channels, out int error);

    [DllImport(Library, EntryPoint = "opus_encoder_ctl", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int SetEncoderControl(OpusHandle encoder, int request, int bitrate);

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

    [DllImport(Library, EntryPoint = "opus_packet_has_lbrr", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern int HasFec(byte* payload, int length);

    [DllImport(Library, EntryPoint = "opus_encoder_destroy", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern void DestroyEncoder(nint encoder);

    [DllImport(Library, EntryPoint = "opus_decoder_destroy", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern void DestroyDecoder(nint decoder);
}
