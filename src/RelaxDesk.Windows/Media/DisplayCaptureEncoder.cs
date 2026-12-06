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
    H264Encoder? encoder;
    readonly bool hardware;
    readonly bool failHardwareForVerification;
    readonly int fps, bitrate, gopSeconds;
    readonly Action<string>? diagnostic;
    readonly bool failDuringEncodeForVerification;
    bool awaitingKeyframe = true;
    bool disposed;
    readonly SoftwareEncodeRate softwareEncodeRate = new();
    readonly bool scaled;
    readonly int videoGeneration;
    byte[]? readbackBuffer;
    byte[]? scaledBuffer;
    long sequence;
    readonly long origin = Stopwatch.GetTimestamp();

    public int EffectiveFramesPerSecond => Math.Min(fps, softwareEncodeRate.Limit);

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
        this.hardware = hardware;
        this.failHardwareForVerification = failHardwareForVerification;
        this.failDuringEncodeForVerification = failDuringEncodeForVerification;
        scaled = region.VideoRegion.Width != region.DisplayBounds.Width ||
            region.VideoRegion.Height != region.DisplayBounds.Height;
    }

    H264Encoder OpenEncoder()
    {
        var dxgi = hardware ? capture as DxgiCaptureBackend : null;
        try
        {
            if (hardware && failHardwareForVerification)
                throw new ExternalException("Injected display hardware encoder initialization failure");
            return new(dxgi, region.VideoRegion.Width, region.VideoRegion.Height, hardware, fps, bitrate, gopSeconds);
        }
        catch (Exception error) when (hardware && error is (ExternalException or DllNotFoundException or BadImageFormatException))
        {
            diagnostic?.Invoke($"display_encoder_fallback error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            return new(null, region.VideoRegion.Width, region.VideoRegion.Height, false, fps, bitrate, gopSeconds);
        }
    }

    public MediaFrame? Read(bool forceKeyFrame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long began = Stopwatch.GetTimestamp();
        var captured = CaptureFrameRefresh.Read(capture, forceKeyFrame || awaitingKeyframe);
        if (captured is null) return null;
        if (captured.Width != region.DisplayBounds.Width || captured.Height != region.DisplayBounds.Height)
            throw new InvalidDataException("Capture no longer matches the bound display dimensions");
        long initializationStarted = Stopwatch.GetTimestamp();
        // The video processor needs the first capture texture to configure input dimensions.
        encoder ??= OpenEncoder();
        long initialization = Stopwatch.GetTimestamp() - initializationStarted;
        bool gpu = encoder.Hardware && capture is DxgiCaptureBackend;
        byte[]? pixels = gpu ? null : CaptureFrameRefresh.ReadPixels(capture, captured, ref readbackBuffer);
        long captureEnded = Stopwatch.GetTimestamp();
        long captureMicroseconds = (long)Stopwatch.GetElapsedTime(began, captureEnded - initialization).TotalMicroseconds;
        began = captureEnded - initialization;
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
            if (pixels is null)
            {
                long readbackStarted = Stopwatch.GetTimestamp();
                pixels = CaptureFrameRefresh.ReadPixels(capture, captured, ref readbackBuffer);
                long readbackTicks = Stopwatch.GetTimestamp() - readbackStarted;
                captureMicroseconds += (long)Stopwatch.GetElapsedTime(0, readbackTicks).TotalMicroseconds;
                began += readbackTicks;
            }
            packet = EncodePixels(pixels, keyFrame: true);
        }
        if (packet is null || (awaitingKeyframe && !packet.KeyFrame)) return null;
        awaitingKeyframe = false;
        return new(MediaCodec.H264, ++sequence, packet.Timestamp, region.VideoRegion.Width, region.VideoRegion.Height,
            packet.KeyFrame, encoder.Hardware, captureMicroseconds, (long)Stopwatch.GetElapsedTime(began).TotalMicroseconds,
            [], packet.Data, region.Generation, VideoGeneration: videoGeneration);

        EncodedVideo? EncodePixels(byte[] source, bool keyFrame)
        {
            long encodeStarted = Stopwatch.GetTimestamp();
            if (scaled)
            {
                int outputWidth = region.VideoRegion.Width, outputHeight = region.VideoRegion.Height;
                scaledBuffer ??= new byte[checked(outputWidth * outputHeight * 4)];
                BgraDownsampling.ResizeInto(source, captured.Width, captured.Height, scaledBuffer, outputWidth, outputHeight);
                source = scaledBuffer;
            }
            var encoded = encoder.EncodeBgra(source, time, keyFrame);
            if (!encoder.Hardware)
                softwareEncodeRate.Observe(Stopwatch.GetElapsedTime(encodeStarted).TotalMilliseconds);
            return encoded;
        }
    }

    public void Dispose()
    {
        encoder?.Dispose();
        disposed = true;
    }
}
