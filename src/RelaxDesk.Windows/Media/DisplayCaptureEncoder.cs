using System.Diagnostics;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

// One capture and codec pair per display. The caller owns the capture backend
// and keeps this encoder on the same thread for its entire lifetime.
public sealed class DisplayCaptureEncoder : IDisposable
{
    readonly ICaptureBackend capture;
    readonly DisplayWindowRegion region;
    readonly H264Encoder encoder;
    readonly bool gpu;
    readonly bool scaled;
    readonly int videoGeneration;
    byte[]? readbackBuffer;
    byte[]? scaledBuffer;
    long sequence;
    readonly long origin = Stopwatch.GetTimestamp();

    public DisplayCaptureEncoder(ICaptureBackend capture, DisplayWindowRegion region, bool hardware, int fps, int bitrate,
        int videoGeneration = 1, int gopSeconds = 0)
    {
        this.capture = capture;
        this.region = region;
        this.videoGeneration = videoGeneration;
        var dxgi = hardware ? capture as DxgiCaptureBackend : null;
        gpu = dxgi is not null;
        scaled = region.VideoRegion.Width != region.DisplayBounds.Width ||
            region.VideoRegion.Height != region.DisplayBounds.Height;
        encoder = new(dxgi, region.VideoRegion.Width, region.VideoRegion.Height, hardware, fps, bitrate, gopSeconds);
    }

    public MediaFrame? Read(bool forceKeyFrame)
    {
        long began = Stopwatch.GetTimestamp();
        var captured = CaptureFrameRefresh.Read(capture, forceKeyFrame || sequence == 0);
        if (captured is null) return null;
        if (captured.Width != region.DisplayBounds.Width || captured.Height != region.DisplayBounds.Height)
            throw new InvalidDataException("Capture no longer matches the bound display dimensions");
        byte[]? pixels = gpu ? null : CaptureFrameRefresh.ReadPixels(capture, captured, ref readbackBuffer);
        long captureMicroseconds = (long)Stopwatch.GetElapsedTime(began).TotalMicroseconds;
        began = Stopwatch.GetTimestamp();
        if (pixels is not null && scaled)
        {
            int outputWidth = region.VideoRegion.Width, outputHeight = region.VideoRegion.Height;
            scaledBuffer ??= new byte[checked(outputWidth * outputHeight * 4)];
            BgraDownsampling.ResizeInto(pixels, captured.Width, captured.Height, scaledBuffer, outputWidth, outputHeight);
            pixels = scaledBuffer;
        }
        long time = Stopwatch.GetElapsedTime(origin).Ticks;
        bool key = forceKeyFrame || sequence == 0;
        var packet = pixels is null ? encoder.EncodeGpu(time, key) : encoder.EncodeBgra(pixels, time, key);
        if (packet is null || (sequence == 0 && !packet.KeyFrame)) return null;
        return new(MediaCodec.H264, ++sequence, packet.Timestamp, region.VideoRegion.Width, region.VideoRegion.Height,
            packet.KeyFrame, encoder.Hardware, captureMicroseconds, (long)Stopwatch.GetElapsedTime(began).TotalMicroseconds,
            [], packet.Data, region.Generation, VideoGeneration: videoGeneration);
    }

    public void Dispose() => encoder.Dispose();
}
