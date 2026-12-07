using System.Diagnostics;
using System.Runtime.InteropServices;
using RelaxDesk.Core;
namespace RelaxDesk.Windows;

public sealed class DecodedMedia(MediaFrame frame, byte[] pixels, CaptureMetadata metadata, double decodeMilliseconds,
    long decodedAt, bool hardwareDecoded, DecodeTiming timing = default) : IDisposable
{
    public MediaFrame Frame { get; } = frame;
    public byte[] Pixels { get; } = pixels;
    public CaptureMetadata Metadata { get; } = metadata;
    public double DecodeMilliseconds { get; } = decodeMilliseconds;
    public long DecodedAt { get; } = decodedAt;
    public bool HardwareDecoded { get; } = hardwareDecoded;
    public DecodeTiming Timing { get; } = timing;
    internal Action<byte[]>? ReturnPixels;

    public void Dispose() => Interlocked.Exchange(ref ReturnPixels, null)?.Invoke(Pixels);
}
public sealed record DecodedSurface(MediaFrame Frame, GpuVideoFrame Surface, CaptureMetadata Metadata, double DecodeMilliseconds, DecodeTiming Timing) : IDisposable
{
    public void Dispose() => Surface.Dispose();
}

public sealed class MediaDecoder : IDisposable
{
    readonly VideoContinuity continuity = new();
    readonly object pixelSync = new();
    readonly Stack<byte[]> availablePixels = new(3);
    int pixelSize;

    byte[] RentPixels(int length)
    {
        lock (pixelSync)
        {
            if (pixelSize != length)
            {
                availablePixels.Clear();
                pixelSize = length;
            }
            if (availablePixels.TryPop(out var pixels)) return pixels;
        }
        return new byte[length];
    }

    void ReturnPixels(byte[] pixels)
    {
        lock (pixelSync)
        {
            if (pixels.Length == pixelSize && availablePixels.Count < 3)
                availablePixels.Push(pixels);
        }
    }
    readonly Action requestKeyFrame;
    readonly Action<string> diagnostic;
    H264Decoder? decoder;
    readonly H264444Codec.Decoder? chroma444;
    readonly CancellationToken cancellation;
    readonly bool losslessRgbDelta;
    readonly bool chromaShortGop;
    byte[]? rgbReference;
    long rgbReferenceSequence;
    int width, height;
    MediaCodec codec;
    bool requested, disableHardware;
    bool? previousHardwareEncoder;
    long displayGeneration;
    int videoGeneration;
    public int Generation { get; private set; }
    internal bool ReusedFirstFrame { get; private set; }
    public MediaDecoder(Action requestKeyFrame, Action<string>? diagnostic = null, bool preferHardware = true,
        H264444Codec? highChroma = null, CancellationToken cancellation = default, bool losslessRgbDelta = false,
        bool allowChromaSixThreads = false, bool chromaShortGop = false)
    {
        this.requestKeyFrame = requestKeyFrame;
        this.diagnostic = diagnostic ?? (_ => { });
        disableHardware = !preferHardware;
        chroma444 = highChroma?.CreateDecoder(allowSixThreads: allowChromaSixThreads);
        this.cancellation = cancellation;
        this.losslessRgbDelta = losslessRgbDelta;
        this.chromaShortGop = chromaShortGop;
    }
    internal void EnableChromaStageTiming()
    {
        if (chroma444 is not null) chroma444.MeasureStages = true;
    }
    internal (double FrameHeaderMs, double PixelPipeMs, double ExpandMs)? ChromaStageTiming => chroma444?.LastStages;
    internal int ChromaWorkerStarts => chroma444?.WorkerStarts ?? 0;

    bool WaitForKeyFrame()
    {
        rgbReferenceSequence = 0;
        continuity.RequireKeyFrame();
        if (!requested)
        {
            requested = true;
            requestKeyFrame();
        }
        return false;
    }

    bool Prepare(MediaFrame frame, out bool flushDecoder)
    {
        ReusedFirstFrame = false;
        flushDecoder = false;
        bool reset = continuity.NeedsKeyFrame;
        // RGB deltas name their reference explicitly. The Host may drop captures before sending them.
        if (!continuity.Accept(frame, allowSequenceGap: losslessRgbDelta && frame.Codec == MediaCodec.DeflateBgraDelta))
            return WaitForKeyFrame();
        var baseCodec = VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
        bool sourceChanged = frame.Width != width || frame.Height != height || baseCodec != codec ||
            frame.DisplayGeneration != displayGeneration ||
            (previousHardwareEncoder is not null && previousHardwareEncoder != frame.HardwareEncoded);
        if (sourceChanged || frame.VideoGeneration != videoGeneration)
        {
            if (!frame.KeyFrame) return WaitForKeyFrame();
            // A same-generation gap leaves the worker ready for an IDR to clear its references.
            if ((codec == MediaCodec.H264444 && baseCodec != codec) || (chromaShortGop && baseCodec == MediaCodec.H264444))
                chroma444?.Reset();
            flushDecoder = !sourceChanged && !reset && decoder is not null && codec == MediaCodec.H264;
            reset = true;
            width = frame.Width;
            height = frame.Height;
            codec = baseCodec;
            displayGeneration = frame.DisplayGeneration;
            videoGeneration = frame.VideoGeneration;
            if (codec != MediaCodec.DeflateBgra) rgbReference = null;
        }
        previousHardwareEncoder = frame.HardwareEncoded;
        if (reset)
        {
            if (!flushDecoder) DiscardDecoder();
            rgbReferenceSequence = 0;
            requested = false;
            Generation++;
        }
        return true;
    }
    void DiscardDecoder()
    {
        decoder?.Dispose();
        decoder = null;
    }

    public DecodedSurface? DecodeSurface(MediaFrame frame)
    {
        if (!Prepare(frame, out bool flushDecoder)) return null;
        if (frame.Codec != MediaCodec.H264) throw new NotSupportedException("GPU rendering requires negotiated H264");
        var metadata = CaptureMetadataCodec.Decode(frame.Metadata); PointerCompositor.Validate(metadata);
        var timer = Stopwatch.StartNew();
        GpuVideoFrame? surface = null;
        if (flushDecoder)
        {
            try
            {
                decoder!.Flush();
                surface = decoder.DecodeGpu(frame.Data, frame.Timestamp100ns);
            }
            catch (ExternalException error)
            {
                diagnostic($"H264 surface decoder reuse failed: {error.Message}");
            }
            if (surface is null) DiscardDecoder();
            else ReusedFirstFrame = true;
        }
        if (surface is null)
        {
            decoder ??= new(width, height, true);
            surface = decoder.DecodeGpu(frame.Data, frame.Timestamp100ns);
        }
        return surface is null ? null : new(frame, surface, metadata, timer.Elapsed.TotalMilliseconds, decoder!.Timing);
    }
    public DecodedMedia? Decode(MediaFrame frame) => Decode(frame, pooled: false);

    // The caller owns the returned frame until it presents or discards it.
    public DecodedMedia? DecodePooled(MediaFrame frame) => Decode(frame, pooled: true);

    internal void TerminateChromaWorkerForVerification() =>
        (chroma444 ?? throw new InvalidOperationException("No 4:4:4 decoder")).TerminateWorkerForVerification();

    DecodedMedia? Decode(MediaFrame frame, bool pooled)
    {
        if (!Prepare(frame, out bool flushDecoder)) return null;
        long started = Stopwatch.GetTimestamp();
        var metadata = CaptureMetadataCodec.Decode(frame.Metadata);
        PointerCompositor.Validate(metadata);
        int size = checked(frame.Width * frame.Height * 4);
        byte[] pixels = pooled ? RentPixels(size) : new byte[size];
        Action<byte[]>? release = pooled ? ReturnPixels : null;
        try
        {
            if (frame.Codec == MediaCodec.H264444)
            {
                if (chroma444 is null || (!frame.KeyFrame && !chromaShortGop))
                    throw new InvalidDataException("H.264 4:4:4 decoder unavailable");
                try { chroma444.DecodeInto(frame.Data, frame.Width, frame.Height, pixels, cancellation, frame.KeyFrame); }
                catch (IOException error) when (chromaShortGop && !frame.KeyFrame && !cancellation.IsCancellationRequested)
                {
                    diagnostic($"H.264 4:4:4 reference lost: {error.Message}");
                    WaitForKeyFrame();
                    return null;
                }
            }
            else if (codec == MediaCodec.DeflateBgra)
            {
                if (!DecodeRgb(frame, pixels)) return null;
            }
            else if (!DecodeH264(frame, pixels, flushDecoder)) return null;

            var decoded = new DecodedMedia(frame, pixels, metadata, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Stopwatch.GetTimestamp(), decoder?.Hardware == true, decoder?.Timing ?? default) { ReturnPixels = release };
            release = null;
            return decoded;
        }
        finally
        {
            release?.Invoke(pixels);
        }
    }

    bool DecodeRgb(MediaFrame frame, byte[] pixels)
    {
        long previousSequence = rgbReferenceSequence;
        rgbReferenceSequence = 0;
        switch (frame.Codec)
        {
            case MediaCodec.DeflateBgraTiles:
                LosslessRgbTiles.Decode(frame, pixels);
                break;
            case MediaCodec.DeflateBgraDelta:
                if (!losslessRgbDelta) throw new InvalidDataException("RGB delta decoder unavailable");
                if (previousSequence == 0 || rgbReference is null ||
                    !LosslessRgbDelta.Decode(frame, rgbReference, previousSequence, pixels))
                    return WaitForKeyFrame();
                break;
            default:
                DeflateBgra.Decode(frame, pixels);
                break;
        }
        if (losslessRgbDelta)
        {
            if (rgbReference?.Length != pixels.Length) rgbReference = new byte[pixels.Length];
            // The presentation queue can dispose or replace the decoded frame before the next read.
            pixels.CopyTo(rgbReference, 0);
            rgbReferenceSequence = frame.Sequence;
        }
        return true;
    }

    bool DecodeH264(MediaFrame frame, byte[] pixels, bool flushDecoder)
    {
        if (flushDecoder)
        {
            try
            {
                decoder!.Flush();
                if (decoder.DecodeInto(frame.Data, frame.Timestamp100ns, pixels))
                {
                    ReusedFirstFrame = true;
                    return true;
                }
            }
            catch (ExternalException error)
            {
                diagnostic($"H264 bitmap decoder reuse failed: {error.Message}");
            }
            DiscardDecoder();
        }
        if (decoder is null)
        {
            try { decoder = new(width, height, !disableHardware); }
            catch (ExternalException error)
            {
                diagnostic($"GPU decoder unavailable: {error.Message}; using software H264");
                disableHardware = true;
                decoder = new(width, height);
            }
        }
        try { return decoder.DecodeInto(frame.Data, frame.Timestamp100ns, pixels); }
        catch (ExternalException error) when (decoder.Hardware)
        {
            diagnostic($"GPU decode failed: {error.Message}; resetting to software");
            decoder.Dispose(); decoder = null; disableHardware = true;
            if (!frame.KeyFrame) { continuity.RequireKeyFrame(); requestKeyFrame(); return false; }
            decoder = new(width, height);
            return decoder.DecodeInto(frame.Data, frame.Timestamp100ns, pixels);
        }
    }

    public void Dispose()
    {
        rgbReference = null;
        lock (pixelSync)
        {
            pixelSize = 0;
            availablePixels.Clear();
        }
        decoder?.Dispose();
        chroma444?.Dispose();
    }
}
