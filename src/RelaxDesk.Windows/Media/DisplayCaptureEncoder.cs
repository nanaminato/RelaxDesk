using System.Diagnostics;
using System.Runtime.InteropServices;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

// One capture and codec pair per display. The caller owns the capture backend
// and keeps this encoder on the same thread for its entire lifetime.
public sealed class DisplayCaptureEncoder : IDisposable
{
    readonly ICaptureBackend capture;
    readonly DisplayWindowRegion region;
    H264Encoder encoder;
    readonly int fps, bitrate, gopSeconds;
    readonly Action<string>? diagnostic;
    readonly bool failDuringEncodeForVerification;
    bool awaitingKeyframe = true;
    readonly bool scaled;
    readonly int videoGeneration;
    byte[]? readbackBuffer;
    byte[]? scaledBuffer;
    long sequence;
    readonly long origin = Stopwatch.GetTimestamp();

    public DisplayCaptureEncoder(ICaptureBackend capture, DisplayWindowRegion region, bool hardware, int fps, int bitrate,
        int videoGeneration = 1, int gopSeconds = 0, Action<string>? diagnostic = null)
        : this(capture, region, hardware, fps, bitrate, videoGeneration, gopSeconds, diagnostic, false)
    { }

    internal DisplayCaptureEncoder(ICaptureBackend capture, DisplayWindowRegion region, bool hardware, int fps, int bitrate,
        int videoGeneration, int gopSeconds, Action<string>? diagnostic, bool failHardwareForVerification,
        bool failDuringEncodeForVerification = false)
    {
        this.capture = capture;
        this.region = region;
        this.videoGeneration = videoGeneration;
        this.fps = fps;
        this.bitrate = bitrate;
        this.gopSeconds = gopSeconds;
        this.diagnostic = diagnostic;
        this.failDuringEncodeForVerification = failDuringEncodeForVerification;
        var dxgi = hardware ? capture as DxgiCaptureBackend : null;
        scaled = region.VideoRegion.Width != region.DisplayBounds.Width ||
            region.VideoRegion.Height != region.DisplayBounds.Height;
        try
        {
            if (hardware && failHardwareForVerification)
                throw new ExternalException("Injected display hardware encoder initialization failure");
            encoder = new(dxgi, region.VideoRegion.Width, region.VideoRegion.Height, hardware, fps, bitrate, gopSeconds);
        }
        catch (Exception error) when (hardware && error is (ExternalException or DllNotFoundException or BadImageFormatException))
        {
            diagnostic?.Invoke($"display_encoder_fallback error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            encoder = new(null, region.VideoRegion.Width, region.VideoRegion.Height, false, fps, bitrate, gopSeconds);
        }
    }

    public MediaFrame? Read(bool forceKeyFrame)
    {
        long began = Stopwatch.GetTimestamp();
        var captured = CaptureFrameRefresh.Read(capture, forceKeyFrame || awaitingKeyframe);
        if (captured is null) return null;
        if (captured.Width != region.DisplayBounds.Width || captured.Height != region.DisplayBounds.Height)
            throw new InvalidDataException("Capture no longer matches the bound display dimensions");
        bool gpu = encoder.Hardware && capture is DxgiCaptureBackend;
        byte[]? pixels = gpu ? null : CaptureFrameRefresh.ReadPixels(capture, captured, ref readbackBuffer);
        long captureMicroseconds = (long)Stopwatch.GetElapsedTime(began).TotalMicroseconds;
        began = Stopwatch.GetTimestamp();
        long time = Stopwatch.GetElapsedTime(origin).Ticks;
        bool key = forceKeyFrame || awaitingKeyframe;
        EncodedVideo? packet;
        try
        {
            if (encoder.Hardware && failDuringEncodeForVerification && sequence > 0)
                throw new ExternalException("Injected display hardware encoder submission failure", unchecked((int)0x80004005));
            packet = pixels is null ? encoder.EncodeGpu(time, key) : EncodePixels(pixels, key);
        }
        catch (ExternalException error) when (encoder.Hardware && error.HResult is not
            (unchecked((int)0x887A0026) or unchecked((int)0x887A0005) or unchecked((int)0x887A0007)))
        {
            diagnostic?.Invoke($"display_encoder_runtime_fallback hresult=0x{error.HResult:X8}");
            encoder.Dispose();
            encoder = new(null, region.VideoRegion.Width, region.VideoRegion.Height, false, fps, bitrate, gopSeconds);
            awaitingKeyframe = true;
            pixels ??= CaptureFrameRefresh.ReadPixels(capture, captured, ref readbackBuffer);
            packet = EncodePixels(pixels, keyFrame: true);
        }
        if (packet is null || (awaitingKeyframe && !packet.KeyFrame)) return null;
        awaitingKeyframe = false;
        return new(MediaCodec.H264, ++sequence, packet.Timestamp, region.VideoRegion.Width, region.VideoRegion.Height,
            packet.KeyFrame, encoder.Hardware, captureMicroseconds, (long)Stopwatch.GetElapsedTime(began).TotalMicroseconds,
            [], packet.Data, region.Generation, VideoGeneration: videoGeneration);

        EncodedVideo? EncodePixels(byte[] source, bool keyFrame)
        {
            if (scaled)
            {
                int outputWidth = region.VideoRegion.Width, outputHeight = region.VideoRegion.Height;
                scaledBuffer ??= new byte[checked(outputWidth * outputHeight * 4)];
                BgraDownsampling.ResizeInto(source, captured.Width, captured.Height, scaledBuffer, outputWidth, outputHeight);
                source = scaledBuffer;
            }
            return encoder.EncodeBgra(source, time, keyFrame);
        }
    }

    public void Dispose() => encoder.Dispose();
}
