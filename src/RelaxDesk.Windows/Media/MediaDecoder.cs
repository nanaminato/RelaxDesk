using System.Diagnostics;
using System.Runtime.InteropServices;
using RelaxDesk.Core.Media;
using RelaxDesk.Windows.Capture;

namespace RelaxDesk.Windows.Media;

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
    private readonly VideoContinuity _continuity = new();
    private readonly object _pixelSync = new();
    private readonly Stack<byte[]> _availablePixels = new(3);
    private int _pixelSize;

    private byte[] RentPixels(int length)
    {
        lock (_pixelSync)
        {
            if (_pixelSize != length)
            {
                _availablePixels.Clear();
                _pixelSize = length;
            }
            if (_availablePixels.TryPop(out var pixels)) return pixels;
        }
        return new byte[length];
    }

    private void ReturnPixels(byte[] pixels)
    {
        lock (_pixelSync)
        {
            if (pixels.Length == _pixelSize && _availablePixels.Count < 3)
                _availablePixels.Push(pixels);
        }
    }

    private readonly Action _requestKeyFrame;
    private readonly Action<string> _diagnostic;
    private H264Decoder? _decoder;
    private readonly H264444Codec.Decoder? _chroma444;
    private readonly Hevc444Codec.Decoder? _hevc444;
    private readonly CancellationToken _cancellation;
    private readonly bool _losslessRgbDelta;
    private readonly bool _chromaShortGop;
    private byte[]? _rgbReference;
    private long _rgbReferenceSequence;
    private byte[]? _lastSurfacePointerPayload;
    private byte[]? _lastSurfacePointerShape;
    private (uint Type, uint Width, uint Height, uint Pitch) _lastSurfacePointerHeader;
    private int _width, _height;
    private MediaCodec _codec;
    private bool _hdr;
    private bool _disableHardware;
    public KeyFrameRecovery Recovery { get; init; } = new();
    private bool? _previousHardwareEncoder;
    private long _displayGeneration;
    private int _videoGeneration;
    public int Generation { get; private set; }
    internal bool ReusedFirstFrame { get; private set; }
    public MediaDecoder(Action requestKeyFrame, Action<string>? diagnostic = null, bool preferHardware = true,
        H264444Codec? highChroma = null, CancellationToken cancellation = default, bool losslessRgbDelta = false,
        bool allowChromaSixThreads = false, bool chromaShortGop = false, Hevc444Codec? hevc444 = null)
    {
        _requestKeyFrame = requestKeyFrame;
        _diagnostic = diagnostic ?? (_ => { });
        _disableHardware = !preferHardware;
        _chroma444 = highChroma?.CreateDecoder(allowSixThreads: allowChromaSixThreads);
        _hevc444 = hevc444?.CreateDecoder();
        _cancellation = cancellation;
        _losslessRgbDelta = losslessRgbDelta;
        _chromaShortGop = chromaShortGop;
    }
    internal void EnableChromaStageTiming()
    {
        if (_chroma444 is not null) _chroma444.MeasureStages = true;
    }
    internal (double FrameHeaderMs, double PixelPipeMs, double ExpandMs)? ChromaStageTiming => _chroma444?.LastStages;
    internal int ChromaWorkerStarts => _chroma444?.WorkerStarts ?? 0;

    private bool WaitForKeyFrame()
    {
        _rgbReferenceSequence = 0;
        _continuity.RequireKeyFrame();
        if (Recovery.TryRequest()) _requestKeyFrame();
        return false;
    }

    private bool Prepare(MediaFrame frame, out bool flushDecoder)
    {
        ReusedFirstFrame = false;
        flushDecoder = false;
        bool reset = _continuity.NeedsKeyFrame;
        // RGB deltas name their reference explicitly. The Host may drop captures before sending them.
        if (!_continuity.Accept(frame, allowSequenceGap: _losslessRgbDelta && frame.Codec == MediaCodec.DeflateBgraDelta))
            return WaitForKeyFrame();
        var baseCodec = VideoEncoderStatusProtocol.BaseCodec(frame.Codec);
        bool sourceChanged = frame.Width != _width || frame.Height != _height || baseCodec != _codec || frame.HevcHdr != _hdr ||
            frame.DisplayGeneration != _displayGeneration ||
            (_previousHardwareEncoder is not null && _previousHardwareEncoder != frame.HardwareEncoded);
        if (sourceChanged || frame.VideoGeneration != _videoGeneration)
        {
            if (!frame.KeyFrame) return WaitForKeyFrame();
            // A same-generation gap leaves the worker ready for an IDR to clear its references.
            if ((_codec == MediaCodec.H264444 && baseCodec != _codec) || (_chromaShortGop && baseCodec == MediaCodec.H264444))
                _chroma444?.Reset();
            flushDecoder = !sourceChanged && !reset && _decoder is not null && _codec == MediaCodec.H264;
            reset = true;
            _width = frame.Width;
            _height = frame.Height;
            _codec = baseCodec;
            _hdr = frame.HevcHdr;
            _displayGeneration = frame.DisplayGeneration;
            _videoGeneration = frame.VideoGeneration;
            if (_codec != MediaCodec.DeflateBgra) _rgbReference = null;
        }
        _previousHardwareEncoder = frame.HardwareEncoded;
        if (reset)
        {
            if (!flushDecoder) DiscardDecoder();
            _rgbReferenceSequence = 0;
            Recovery.Reset();
            Generation++;
        }
        return true;
    }

    private void DiscardDecoder()
    {
        _decoder?.Dispose();
        _decoder = null;
    }

    public DecodedSurface? DecodeSurface(MediaFrame frame)
    {
        if (!Prepare(frame, out bool flushDecoder)) return null;
        if (!MediaProtocol.IsStandardVideo(frame.Codec)) throw new NotSupportedException("GPU rendering requires negotiated H264");
        var metadata = CaptureMetadataCodec.DecodeSurfaceMetadata(
            frame.Metadata, _lastSurfacePointerPayload, _lastSurfacePointerShape,
            out byte[]? updatedPointerPayload, out bool shapeReused);
        var pointerHeader = (metadata.PointerType, metadata.PointerWidth, metadata.PointerHeight, metadata.PointerPitch);
        if (!shapeReused || (metadata.PointerShape.Length != 0 && pointerHeader != _lastSurfacePointerHeader))
        {
            PointerCompositor.Validate(metadata);
            _lastSurfacePointerHeader = pointerHeader;
            if (updatedPointerPayload is not null)
            {
                _lastSurfacePointerPayload = updatedPointerPayload;
                _lastSurfacePointerShape = metadata.PointerShape;
            }
        }
        long started = Stopwatch.GetTimestamp();
        GpuVideoFrame? surface = null;
        if (flushDecoder)
        {
            try
            {
                _decoder!.Flush();
                surface = _decoder.DecodeGpu(frame.Data, frame.Timestamp100Ns);
            }
            catch (ExternalException error)
            {
                _diagnostic($"H264 surface decoder reuse failed: {error.Message}");
            }
            if (surface is null) DiscardDecoder();
            else ReusedFirstFrame = true;
        }
        if (surface is null)
        {
            _decoder ??= new(_width, _height, true, hevc: _codec == MediaCodec.Hevc, av1: _codec == MediaCodec.Av1, hdr: _hdr);
            surface = _decoder.DecodeGpu(frame.Data, frame.Timestamp100Ns);
        }
        return surface is null ? null : new(frame, surface, metadata, Stopwatch.GetElapsedTime(started).TotalMilliseconds, _decoder!.Timing);
    }
    public DecodedMedia? Decode(MediaFrame frame) => Decode(frame, pooled: false);

    // The caller owns the returned frame until it presents or discards it.
    public DecodedMedia? DecodePooled(MediaFrame frame) => Decode(frame, pooled: true);

    internal void TerminateChromaWorkerForVerification() =>
        (_chroma444 ?? throw new InvalidOperationException("No 4:4:4 decoder")).TerminateWorkerForVerification();

    private DecodedMedia? Decode(MediaFrame frame, bool pooled)
    {
        if (frame.HevcHdr) throw new NotSupportedException("HDR requires GPU rendering");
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
                if (_chroma444 is null)
                    throw new InvalidDataException("H.264 4:4:4 decoder unavailable");
                // Older in-process Hosts emitted predicted frames even in all-intra sessions.
                // Prepare has already checked sequence continuity, generation and source.
                try { _chroma444.DecodeInto(frame.Data, frame.Width, frame.Height, pixels, _cancellation, frame.KeyFrame); }
                catch (IOException error) when (!frame.KeyFrame && !_cancellation.IsCancellationRequested)
                {
                    _diagnostic($"H.264 4:4:4 reference lost: {error.Message}");
                    WaitForKeyFrame();
                    return null;
                }
            }
            else if (_codec == MediaCodec.Hevc444)
            {
                if (_hevc444 is null) throw new InvalidDataException("HEVC 4:4:4 decoder unavailable");
                try { _hevc444.DecodeInto(frame.Data, _width, _height, pixels, _cancellation, frame.KeyFrame); }
                catch (Exception error) when (!frame.KeyFrame && error is IOException or InvalidDataException)
                {
                    _diagnostic($"HEVC 4:4:4 reference lost: {error.Message}");
                    WaitForKeyFrame();
                    return null;
                }
            }
            else if (_codec == MediaCodec.DeflateBgra)
            {
                if (!DecodeRgb(frame, pixels)) return null;
            }
            else if (_codec is MediaCodec.Hevc or MediaCodec.Av1)
            {
                _decoder ??= new(_width, _height, hardware: true, hevc: _codec == MediaCodec.Hevc, av1: _codec == MediaCodec.Av1);
                if (!_decoder.DecodeInto(frame.Data, frame.Timestamp100Ns, pixels)) return null;
            }
            else if (!DecodeH264(frame, pixels, flushDecoder)) return null;

            var decoded = new DecodedMedia(frame, pixels, metadata, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Stopwatch.GetTimestamp(), _decoder?.Hardware == true, _decoder?.Timing ?? default) { ReturnPixels = release };
            release = null;
            return decoded;
        }
        finally
        {
            release?.Invoke(pixels);
        }
    }

    private bool DecodeRgb(MediaFrame frame, byte[] pixels)
    {
        long previousSequence = _rgbReferenceSequence;
        _rgbReferenceSequence = 0;
        switch (frame.Codec)
        {
            case MediaCodec.DeflateBgraTiles:
                LosslessRgbTiles.Decode(frame, pixels);
                break;
            case MediaCodec.DeflateBgraDelta:
                if (!_losslessRgbDelta) throw new InvalidDataException("RGB delta decoder unavailable");
                if (previousSequence == 0 || _rgbReference is null ||
                    !LosslessRgbDelta.Decode(frame, _rgbReference, previousSequence, pixels))
                    return WaitForKeyFrame();
                break;
            default:
                DeflateBgra.Decode(frame, pixels);
                break;
        }
        if (_losslessRgbDelta)
        {
            if (_rgbReference?.Length != pixels.Length) _rgbReference = new byte[pixels.Length];
            // The presentation queue can dispose or replace the decoded frame before the next read.
            pixels.CopyTo(_rgbReference, 0);
            _rgbReferenceSequence = frame.Sequence;
        }
        return true;
    }

    private bool DecodeH264(MediaFrame frame, byte[] pixels, bool flushDecoder)
    {
        if (flushDecoder)
        {
            try
            {
                _decoder!.Flush();
                if (_decoder.DecodeInto(frame.Data, frame.Timestamp100Ns, pixels))
                {
                    ReusedFirstFrame = true;
                    return true;
                }
            }
            catch (ExternalException error)
            {
                _diagnostic($"H264 bitmap decoder reuse failed: {error.Message}");
            }
            DiscardDecoder();
        }
        if (_decoder is null)
        {
            try { _decoder = new(_width, _height, !_disableHardware); }
            catch (ExternalException error)
            {
                _diagnostic($"GPU decoder unavailable: {error.Message}; using software H264");
                _disableHardware = true;
                _decoder = new(_width, _height);
            }
        }
        try { return _decoder.DecodeInto(frame.Data, frame.Timestamp100Ns, pixels); }
        catch (ExternalException error) when (_decoder.Hardware)
        {
            _diagnostic($"GPU decode failed: {error.Message}; resetting to software");
            _decoder.Dispose(); _decoder = null; _disableHardware = true;
            if (!frame.KeyFrame) return WaitForKeyFrame();
            _decoder = new(_width, _height);
            return _decoder.DecodeInto(frame.Data, frame.Timestamp100Ns, pixels);
        }
    }

    public void Dispose()
    {
        _rgbReference = null;
        _lastSurfacePointerPayload = null;
        _lastSurfacePointerShape = null;
        _lastSurfacePointerHeader = default;
        lock (_pixelSync)
        {
            _pixelSize = 0;
            _availablePixels.Clear();
        }
        _decoder?.Dispose();
        _chroma444?.Dispose();
        _hevc444?.Dispose();
    }
}
