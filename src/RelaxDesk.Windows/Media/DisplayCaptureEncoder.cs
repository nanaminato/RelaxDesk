using System.Diagnostics;
using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Transport;
using RelaxDesk.Windows.Capture;

namespace RelaxDesk.Windows.Media;

// One capture and codec pair per display. The caller owns the capture backend
// and keeps this encoder on the same thread for its entire lifetime.
public sealed class DisplayCaptureEncoder : IDisposable
{
    private readonly ICaptureBackend _capture;
    private readonly DisplayWindowRegion _region;
    private H264Encoder? _encoder;
    private bool _preferHardware;
    private readonly bool _qsvIntraRefresh;
    private readonly bool _failHardwareForVerification;
    private readonly int _fps, _bitrate, _gopSeconds, _bitrateFrameLimit, _qualityQp;
    private VideoRateControlPreference _rateControl;
    private QualityVideoBudget? _qualityBudget;
    private readonly Action<string>? _diagnostic;
    private readonly bool _failDuringEncodeForVerification;
    private bool _awaitingKeyframe = true;
    private bool _disposed;
    private readonly SoftwareEncodeRate _softwareEncodeRate = new();
    private readonly bool _scaled;
    private readonly int _videoGeneration;
    private byte[]? _readbackBuffer;
    private byte[]? _scaledBuffer;
    private long _sequence;
    private readonly long _origin = Stopwatch.GetTimestamp();

    public int EffectiveFramesPerSecond => Math.Min(_bitrateFrameLimit, _softwareEncodeRate.Limit);
    internal EncoderRateControl? ReadRateControl() => _encoder?.ReadRateControl();

    public DisplayCaptureEncoder(ICaptureBackend capture, DisplayWindowRegion region, bool hardware, int fps, int bitrate,
        int videoGeneration = 1, int gopSeconds = 0, Action<string>? diagnostic = null,
        VideoRateControlPreference rateControl = VideoRateControlPreference.Auto, int qualityQp = 0, bool qsvIntraRefresh = false)
        : this(capture, region, hardware, fps, bitrate, videoGeneration, gopSeconds, diagnostic, false,
            rateControl: rateControl, qualityQp: qualityQp)
    { _qsvIntraRefresh = qsvIntraRefresh; }

    internal DisplayCaptureEncoder(ICaptureBackend capture, DisplayWindowRegion region, bool hardware, int fps, int bitrate,
        int videoGeneration, int gopSeconds, Action<string>? diagnostic, bool failHardwareForVerification,
        bool failDuringEncodeForVerification = false, VideoRateControlPreference rateControl = VideoRateControlPreference.Auto,
        int qualityQp = 0)
    {
        _capture = capture;
        _region = region;
        _videoGeneration = videoGeneration;
        _fps = fps;
        _bitrate = bitrate;
        _bitrateFrameLimit = QuicBitrateController.FramesPerSecond(fps, bitrate);
        _gopSeconds = gopSeconds;
        _rateControl = rateControl;
        _qualityQp = qualityQp;
        _diagnostic = diagnostic;
        _preferHardware = hardware;
        _failHardwareForVerification = failHardwareForVerification;
        _failDuringEncodeForVerification = failDuringEncodeForVerification;
        _scaled = region.VideoRegion.Width != region.DisplayBounds.Width ||
            region.VideoRegion.Height != region.DisplayBounds.Height;
        if (capture is DxgiCaptureBackend dxgi) dxgi.SetFrameRateHint(fps);
    }

    private H264Encoder OpenEncoder()
    {
        H264Encoder created;
        try
        {
            if (_preferHardware && _failHardwareForVerification)
                throw new ExternalException("Injected display hardware encoder initialization failure");
            created = CreateEncoder(_preferHardware);
        }
        catch (Exception error) when (_preferHardware && error is (ExternalException or DllNotFoundException or BadImageFormatException))
        {
            _diagnostic?.Invoke($"display_encoder_fallback error_type={error.GetType().Name} hresult=0x{error.HResult:X8}");
            _preferHardware = false;
            created = CreateEncoder(false);
        }
        return created;
    }

    private H264Encoder CreateEncoder(bool hardware)
    {
        var created = new H264Encoder(hardware ? _capture as DxgiCaptureBackend : null,
            _region.VideoRegion.Width, _region.VideoRegion.Height, hardware, _fps, _bitrate, _gopSeconds,
            _rateControl, _rateControl == VideoRateControlPreference.ConstantQuality ? _qualityQp : 0, qsvIntraRefresh: _qsvIntraRefresh);
        if (_rateControl == VideoRateControlPreference.ConstantQuality && created.ReadRateControl()?.Mode != 0)
            _qualityBudget ??= new QualityVideoBudget();
        else
            _qualityBudget = null;
        return created;
    }

    public MediaFrame? Read(bool forceKeyFrame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long began = Stopwatch.GetTimestamp();
        var captured = CaptureFrameRefresh.Read(_capture, forceKeyFrame || _awaitingKeyframe);
        if (captured is null) return null;
        if (captured.Width != _region.DisplayBounds.Width || captured.Height != _region.DisplayBounds.Height)
            throw new InvalidDataException("Capture no longer matches the bound display dimensions");
        long initializationStarted = Stopwatch.GetTimestamp();
        // The video processor needs the first capture texture to configure input dimensions.
        _encoder ??= OpenEncoder();
        long initialization = Stopwatch.GetTimestamp() - initializationStarted;
        bool gpu = _encoder.Hardware && _capture is DxgiCaptureBackend;
        byte[]? pixels = gpu ? null : CaptureFrameRefresh.ReadPixels(_capture, captured, ref _readbackBuffer);
        long captureEnded = Stopwatch.GetTimestamp();
        long captureMicroseconds = (long)Stopwatch.GetElapsedTime(began, captureEnded - initialization).TotalMicroseconds;
        began = captureEnded - initialization;
        long time = Stopwatch.GetElapsedTime(_origin).Ticks;
        bool key = forceKeyFrame || _awaitingKeyframe;
        EncodedVideo? packet;
        try
        {
            if (_encoder.Hardware && _failDuringEncodeForVerification && _sequence > 0)
                throw new ExternalException("Injected display hardware encoder submission failure", unchecked((int)0x80004005));
            packet = pixels is null ? _encoder.EncodeGpu(time, key) : EncodePixels(pixels, key);
        }
        catch (ExternalException error) when (_encoder.Hardware && error.HResult is not
            (unchecked((int)0x887A0026) or unchecked((int)0x887A0005) or unchecked((int)0x887A0007)))
        {
            _diagnostic?.Invoke($"display_encoder_runtime_fallback hresult=0x{error.HResult:X8}");
            _encoder.Dispose();
            _preferHardware = false;
            _encoder = CreateEncoder(false);
            _awaitingKeyframe = true;
            if (pixels is null)
            {
                long readbackStarted = Stopwatch.GetTimestamp();
                pixels = CaptureFrameRefresh.ReadPixels(_capture, captured, ref _readbackBuffer);
                long readbackTicks = Stopwatch.GetTimestamp() - readbackStarted;
                captureMicroseconds += (long)Stopwatch.GetElapsedTime(0, readbackTicks).TotalMicroseconds;
                began += readbackTicks;
            }
            packet = EncodePixels(pixels, keyFrame: true);
        }
        if (packet is null || (_awaitingKeyframe && !packet.KeyFrame)) return null;
        if (_qualityBudget is not null && !_qualityBudget.TryAdmit(packet.Data.Length, _bitrate))
        {
            _diagnostic?.Invoke($"display_quality_budget_exceeded target={_bitrate} rejected_bytes={packet.Data.Length}");
            _encoder.Dispose();
            _encoder = null;
            _rateControl = VideoRateControlPreference.ConstantBitrate;
            _awaitingKeyframe = true;
            return null;
        }
        _awaitingKeyframe = false;
        return new(MediaCodec.H264, ++_sequence, packet.Timestamp, _region.VideoRegion.Width, _region.VideoRegion.Height,
            packet.KeyFrame, _encoder.Hardware, captureMicroseconds, (long)Stopwatch.GetElapsedTime(began).TotalMicroseconds,
            [], packet.Data, _region.Generation, VideoGeneration: _videoGeneration);

        EncodedVideo? EncodePixels(byte[] source, bool keyFrame)
        {
            long encodeStarted = Stopwatch.GetTimestamp();
            if (_scaled)
            {
                int outputWidth = _region.VideoRegion.Width, outputHeight = _region.VideoRegion.Height;
                _scaledBuffer ??= new byte[checked(outputWidth * outputHeight * 4)];
                BgraDownsampling.ResizeInto(source, captured.Width, captured.Height, _scaledBuffer, outputWidth, outputHeight);
                source = _scaledBuffer;
            }
            var encoded = _encoder.EncodeBgra(source, time, keyFrame);
            if (!_encoder.Hardware)
                _softwareEncodeRate.Observe(Stopwatch.GetElapsedTime(encodeStarted).TotalMilliseconds);
            return encoded;
        }
    }

    public void Dispose()
    {
        _encoder?.Dispose();
        _disposed = true;
    }
}
