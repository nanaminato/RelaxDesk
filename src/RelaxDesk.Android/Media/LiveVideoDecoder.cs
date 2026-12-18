using System.Diagnostics;
using Android.Media;
using Android.OS;
using Android.Views;
using RelaxDesk.Core.Media;
using RelaxDesk.Mobile.Media;
using MediaCodec = RelaxDesk.Core.Media.MediaCodec;
using PlatformCodec = Android.Media.MediaCodec;

namespace RelaxDesk.Mobile;

/// <summary>
/// Continuous, low-latency hardware H.264 and HEVC decoder rendering directly to an Android Surface.
/// Zero Bitmap creation and zero CPU pixel readback on the presentation path.
/// </summary>
internal sealed class LiveVideoDecoder : IDisposable
{
    const string AvcMime = "video/avc", HevcMime = "video/hevc", Av1Mime = "video/av01";
    readonly object surfaceLock = new();
    readonly AndroidPipelineTelemetry telemetry;
    readonly AndroidPipelineDiagnostics diagnostics;
    readonly Action onRecoveryNeeded, onHevcRejected, onAv1Rejected;
    readonly Action<MediaFrame> onPresented;
    readonly PlatformCodec.BufferInfo bufferInfo = new();

    Surface? activeSurface;
    PlatformCodec? decoder;
    string activeCodecName = "-";
    MediaCodec configuredCodec;
    long hevcPendingSince;
    int configuredWidth;
    int configuredHeight;
    int adaptiveWidth, adaptiveHeight;
    bool adaptiveTrial, disableAdaptive;
    int configuredVideoGeneration;
    long configuredDisplayGeneration;
    byte[] configuredSps = [], configuredPps = [];
    readonly Dictionary<long, (long Timestamp, MediaFrame Frame)> submittedAt = new();
    bool disposed;

    public LiveVideoDecoder(AndroidPipelineTelemetry telemetry, AndroidPipelineDiagnostics diagnostics,
        Action onRecoveryNeeded, Action onHevcRejected, Action onAv1Rejected, Action<MediaFrame> onPresented)
    {
        this.telemetry = telemetry;
        this.diagnostics = diagnostics;
        this.onRecoveryNeeded = onRecoveryNeeded;
        this.onHevcRejected = onHevcRejected;
        this.onAv1Rejected = onAv1Rejected;
        this.onPresented = onPresented;
    }

    public static bool CanDecodeHevc()
    {
        try
        {
            using var codec = FindDecoder(HevcMime, 640, 360);
            return codec is not null;
        }
        catch (Exception error) when (error is Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException)
        {
            return false;
        }
    }

    public static bool CanDecodeAv1()
    {
        try
        {
            using var codec = FindDecoder(Av1Mime, 640, 360);
            return codec is not null;
        }
        catch (Exception error) when (error is Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException)
        {
            return false;
        }
    }

    static MediaCodecInfo? FindDecoder(string mime, int width, int height)
    {
        using var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        foreach (var info in list.GetCodecInfos() ?? [])
        {
            if (info.IsEncoder || !info.IsHardwareAccelerated ||
                info.GetSupportedTypes()?.Contains(mime, StringComparer.OrdinalIgnoreCase) != true)
                continue;
            if (info.GetCapabilitiesForType(mime)?.VideoCapabilities?.IsSizeSupported(width, height) == true)
                return info;
        }
        return null;
    }

    public string ActiveCodecName => activeCodecName;

    static string FormatCodecLabel(MediaCodec codec, bool? hardwareEncoded)
    {
        string name = codec switch
        {
            MediaCodec.Av1 => "AV1",
            MediaCodec.Hevc => "H.265",
            MediaCodec.H264 => "H.264",
            MediaCodec.H264444 => "H.264 4:4:4",
            _ => codec.ToString()
        };
        return hardwareEncoded is bool hw ? $"{name} ({(hw ? "HW" : "SW")})" : name;
    }

    public void SetSurface(Surface? surface)
    {
        lock (surfaceLock)
        {
            if (ReferenceEquals(activeSurface, surface)) return;
            ReleaseDecoderLocked();
            activeSurface = surface;
        }
        if (surface is { IsValid: true })
            onRecoveryNeeded();
    }

    public void ProcessFrame(QueuedVideoFrame queued, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var frame = queued.Frame;

        lock (surfaceLock)
        {
            if (disposed || activeSurface is not { IsValid: true } surface)
                return;

            try
            {
                bool needsConfigure = decoder is null ||
                                      configuredDisplayGeneration != frame.DisplayGeneration ||
                                      configuredWidth != frame.Width ||
                                      configuredHeight != frame.Height || configuredCodec != frame.Codec;

                byte[] sps = [], pps = [];
                bool generationChanged = configuredVideoGeneration != frame.VideoGeneration;
                if (needsConfigure || generationChanged || queued.Action == FrameAction.Reconfigure)
                {
                    bool validBootstrap = frame.Codec switch
                    {
                        MediaCodec.Av1 => frame.Data.Length > 0,
                        MediaCodec.Hevc => HevcAccessUnit.TryGetCodecSpecificData(frame.Data, out sps),
                        _ => AvcAccessUnit.TryGetCodecSpecificData(frame.Data, out sps, out pps)
                    };
                    if (!validBootstrap) { onRecoveryNeeded(); return; }
                    bool changed = frame.Codec != MediaCodec.Av1 &&
                        (!sps.AsSpan().SequenceEqual(configuredSps) || !pps.AsSpan().SequenceEqual(configuredPps));
                    needsConfigure |= changed;
                    // The IDR includes the new parameter sets in-band. Only use
                    // seamless playback within the decoder's configured bounds.
                    if (needsConfigure && generationChanged && decoder is not null && frame.KeyFrame &&
                        configuredDisplayGeneration == frame.DisplayGeneration && configuredCodec == frame.Codec &&
                        frame.Width <= adaptiveWidth && frame.Height <= adaptiveHeight)
                    {
                        adaptiveTrial = true;
                        needsConfigure = false;
                        configuredWidth = frame.Width;
                        configuredHeight = frame.Height;
                        configuredSps = sps;
                        configuredPps = pps;
                    }
                }

                if (needsConfigure)
                {
                    long configureStarted = Stopwatch.GetTimestamp();
                    ConfigureDecoderLocked(surface, frame, sps, pps);
                    diagnostics.Add("configure", Stopwatch.GetElapsedTime(configureStarted).TotalMilliseconds);
                    diagnostics.Configured();
                    configuredDisplayGeneration = frame.DisplayGeneration;
                    configuredSps = sps; configuredPps = pps;
                }
                else if (generationChanged && DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Info("RelaxDesk", $"decoder_reuse generation={frame.VideoGeneration} size={frame.Width}x{frame.Height}");
                configuredVideoGeneration = frame.VideoGeneration;

                if (decoder is null) return;

                if (!SubmitInputLocked(decoder, frame, ct))
                {
                    // Decoder input remained stalled; reset and request a fresh IDR.
                    RecoverLocked(frame.Codec);
                    return;
                }
                telemetry.RecordSubmitted(queued.EnqueuedTimestamp);
                diagnostics.Add("receive_to_submit", Stopwatch.GetElapsedTime(queued.EnqueuedTimestamp).TotalMilliseconds);
                diagnostics.Submitted();
                DrainOutputLocked(decoder);
            }
            catch (PlatformCodec.CodecException ex)
            {
#if DEBUG
                if (DiagnosticLogPreference.Enabled)
                    global::Android.Util.Log.Warn("RelaxDeskCodec", $"LiveVideoDecoder error ({ex.ErrorCode}): {ex.DiagnosticInfo}");
#else
                _ = ex;
#endif
                RecoverLocked(frame.Codec);
            }
            catch (Exception error) when (frame.Codec is MediaCodec.Hevc or MediaCodec.Av1 &&
                error is NotSupportedException or InvalidDataException or Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException or Java.IO.IOException)
            {
                RecoverLocked(frame.Codec);
            }
        }
    }

    // Only the decode worker may abandon a stalled reference chain. Network loss
    // alone is not evidence of a broken HEVC implementation.
    public void ResetStalledOutput()
    {
        lock (surfaceLock)
        {
            if (disposed || activeSurface is not { IsValid: true }) return;
            diagnostics.Recovery();
            disableAdaptive |= adaptiveTrial;
            ReleaseDecoderLocked();
            onRecoveryNeeded();
        }
    }

    void RecoverLocked(MediaCodec codec)
    {
        diagnostics.Recovery();
        bool retrySameCodec = adaptiveTrial;
        disableAdaptive |= retrySameCodec;
        ReleaseDecoderLocked();
        if (codec == MediaCodec.Av1 && !retrySameCodec) onAv1Rejected();
        else if (codec == MediaCodec.Hevc && !retrySameCodec) onHevcRejected();
        else onRecoveryNeeded();
    }

    void ConfigureDecoderLocked(Surface surface, MediaFrame frame, byte[] csd0, byte[] csd1)
    {
        ReleaseDecoderLocked();

        int width = frame.Width, height = frame.Height;
        string mime = frame.Codec switch
        {
            MediaCodec.Av1 => Av1Mime,
            MediaCodec.Hevc => HevcMime,
            _ => AvcMime
        };
        using var candidate = FindDecoder(mime, width, height)
            ?? throw new NotSupportedException($"No hardware {frame.Codec} decoder supports {width}x{height}");

        using var format = MediaFormat.CreateVideoFormat(mime, width, height);
        format.SetInteger(MediaFormat.KeyMaxInputSize, Math.Max(2 * 1024 * 1024, width * height));
        format.SetInteger(MediaFormat.KeyPriority, 0); // Realtime priority
        if (!disableAdaptive && candidate.GetCapabilitiesForType(mime)?.IsFeatureSupported("adaptive-playback") == true)
        {
            format.SetInteger("max-width", width);
            format.SetInteger("max-height", height);
            adaptiveWidth = width;
            adaptiveHeight = height;
        }

        bool lowLatency = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var caps = candidate.GetCapabilitiesForType(mime);
            if (caps?.IsFeatureSupported("low-latency") == true)
            {
                format.SetInteger(MediaFormat.KeyLowLatency, 1);
                lowLatency = true;
            }
        }

        using var sequence = csd0.Length == 0 ? null : Java.Nio.ByteBuffer.Wrap(csd0);
        using var picture = csd1.Length == 0 ? null : Java.Nio.ByteBuffer.Wrap(csd1);
        if (sequence is not null) format.SetByteBuffer("csd-0", sequence);
        if (picture is not null) format.SetByteBuffer("csd-1", picture);

        var codec = PlatformCodec.CreateByCodecName(candidate.Name!);
        try
        {
            codec.Configure(format, surface, null, MediaCodecConfigFlags.None);
            codec.Start();
            decoder = codec;
            activeCodecName = candidate.Name ?? mime;
            configuredCodec = frame.Codec;
            configuredWidth = width;
            configuredHeight = height;
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"MediaCodec configured: {activeCodecName} {width}x{height} low_latency={lowLatency} adaptive={adaptiveWidth > 0}");
        }
        catch (Exception error)
        {
            try { codec.Release(); } catch { }
            codec.Dispose();
            if (adaptiveWidth > 0 && error is PlatformCodec.CodecException or Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException)
            {
                decoder = null;
                disableAdaptive = true;
                ConfigureDecoderLocked(surface, frame, csd0, csd1);
                return;
            }
            throw;
        }
    }

    bool SubmitInputLocked(PlatformCodec codec, MediaFrame frame, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromMilliseconds(250))
        {
            ct.ThrowIfCancellationRequested();
            int index = codec.DequeueInputBuffer(4000);
            if (index < 0)
            {
                diagnostics.InputWait();
                DrainOutputLocked(codec);
                continue;
            }

            diagnostics.Add("input_wait", deadline.Elapsed.TotalMilliseconds);
            using var input = codec.GetInputBuffer(index);
            if (input is null) return false;
            input.Clear();
            if (frame.Data.Length > input.Remaining())
                throw new InvalidDataException("Frame exceeds MediaCodec input buffer capacity.");
            input.Put(frame.Data);
            codec.QueueInputBuffer(index, 0, frame.Data.Length, frame.Timestamp100Ns / 10, MediaCodecBufferFlags.None);
            if (configuredCodec is MediaCodec.Hevc or MediaCodec.Av1 && hevcPendingSince == 0)
                hevcPendingSince = Stopwatch.GetTimestamp();
            if (submittedAt.Count >= 64) submittedAt.Remove(submittedAt.Keys.First());
            submittedAt[frame.Timestamp100Ns / 10] = (Stopwatch.GetTimestamp(), frame with { Data = [], Metadata = [] });
            return true;
        }
        return false;
    }

    void DrainOutputLocked(PlatformCodec codec)
    {
        // Drain all ready output buffers immediately for lowest display latency.
        for (int i = 0; i < 4; i++)
        {
            int index = codec.DequeueOutputBuffer(bufferInfo, 0);
            if (index == (int)MediaCodecInfoState.OutputFormatChanged) continue;
            if (index < 0) break;

            bool render = bufferInfo.Size > 0;
            if (submittedAt.TryGetValue(bufferInfo.PresentationTimeUs, out var prior) &&
                prior.Frame.VideoGeneration != configuredVideoGeneration)
            {
                submittedAt.Remove(bufferInfo.PresentationTimeUs);
                render = false;
            }
            long outputReady = Stopwatch.GetTimestamp();
            codec.ReleaseOutputBuffer(index, render);
            if (render)
            {
                adaptiveTrial = false;
                hevcPendingSince = 0;
                long surfaceSubmitted = Stopwatch.GetTimestamp();
                bool known = submittedAt.Remove(bufferInfo.PresentationTimeUs, out var submitted);
                double ms = known ? Stopwatch.GetElapsedTime(submitted.Timestamp, surfaceSubmitted).TotalMilliseconds : 0;
                string codecLabel = FormatCodecLabel(known ? submitted.Frame.Codec : configuredCodec,
                    known ? submitted.Frame.HardwareEncoded : null);
                telemetry.RecordDecodedAndPresented(ms, codecLabel);
                diagnostics.Output(Stopwatch.GetElapsedTime(outputReady, surfaceSubmitted).TotalMilliseconds);
                if (known) diagnostics.Add("submit_to_output", ms);
                if (known) diagnostics.Add("decoder_output_ready", Stopwatch.GetElapsedTime(submitted.Timestamp, outputReady).TotalMilliseconds);
                if (known) onPresented(submitted.Frame);
            }
        }
    }

    public void DrainOutput()
    {
        lock (surfaceLock)
        {
            if (disposed || decoder is null) return;
            try
            {
                DrainOutputLocked(decoder);
                if (hevcPendingSince != 0 && Stopwatch.GetElapsedTime(hevcPendingSince) >= TimeSpan.FromSeconds(2))
                    RecoverLocked(configuredCodec);
            }
            catch (PlatformCodec.CodecException)
            {
                RecoverLocked(configuredCodec);
            }
            catch (Java.Lang.IllegalStateException) when (configuredCodec is MediaCodec.Hevc or MediaCodec.Av1)
            {
                RecoverLocked(configuredCodec);
            }
        }
    }

    void ReleaseDecoderLocked()
    {
        var codec = decoder;
        decoder = null;
        configuredCodec = default;
        hevcPendingSince = 0;
        configuredWidth = 0;
        adaptiveTrial = false;
        adaptiveWidth = adaptiveHeight = 0;
        configuredHeight = 0;
        configuredVideoGeneration = 0;
        configuredDisplayGeneration = 0;
        configuredSps = []; configuredPps = []; submittedAt.Clear();
        if (codec is null) return;
        try { codec.Release(); } catch { }
        try { codec.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (surfaceLock)
        {
            if (disposed) return;
            disposed = true;
            activeSurface = null;
            ReleaseDecoderLocked();
        }
        bufferInfo.Dispose();
    }
}
