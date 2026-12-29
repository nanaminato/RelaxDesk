using System.Diagnostics;
using System.Runtime.InteropServices;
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
    readonly Action onHdrRejected;
    readonly Func<Display?> display;
    bool configuredHdr, hdrRejected;
    long displayChecked;
    MediaCodec configuredCodec;
    long hevcPendingSince;
    int configuredWidth;
    int configuredHeight;
    int adaptiveWidth, adaptiveHeight;
    bool adaptiveTrial, disableAdaptive;
    int configuredVideoGeneration;
    long configuredDisplayGeneration;
    readonly record struct SubmittedFrame(
        long Timestamp,
        MediaCodec Codec,
        long Sequence,
        long Timestamp100Ns,
        int Width,
        int Height,
        bool KeyFrame,
        bool HardwareEncoded,
        long CaptureMicroseconds,
        long EncodeMicroseconds,
        long DisplayGeneration,
        int VideoGeneration,
        bool HevcHdr)
    {
        public MediaFrame ToMetadataFrame() => new(
            Codec, Sequence, Timestamp100Ns, Width, Height,
            KeyFrame, HardwareEncoded, CaptureMicroseconds, EncodeMicroseconds,
            [], [], DisplayGeneration, VideoGeneration, HevcHdr);
    }

    byte[] configuredSps = [], configuredPps = [];
    readonly Dictionary<long, SubmittedFrame> submittedAt = new(64);
    readonly Queue<long> submittedOrder = new(64);
    bool disposed;

    public LiveVideoDecoder(AndroidPipelineTelemetry telemetry, AndroidPipelineDiagnostics diagnostics,
        Action onRecoveryNeeded, Action onHevcRejected, Action onAv1Rejected, Action onHdrRejected, Func<Display?> display, Action<MediaFrame> onPresented)
    {
        this.telemetry = telemetry;
        this.diagnostics = diagnostics;
        this.onRecoveryNeeded = onRecoveryNeeded;
        this.onHevcRejected = onHevcRejected;
        this.onAv1Rejected = onAv1Rejected;
        this.onHdrRejected = onHdrRejected;
        this.display = display;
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

    static bool HdrOutput(Func<Display?> current)
    {
        try
        {
            var screen = current();
            if (screen is not { IsValid: true, IsHdr: true }) return false;
            return OperatingSystem.IsAndroidVersionAtLeast(34)
                ? screen.GetMode()?.GetSupportedHdrTypes()?.Contains((int)HdrType.Hdr10) == true
                : screen.GetHdrCapabilities()?.GetSupportedHdrTypes()?.Contains(HdrType.Hdr10) == true;
        }
        catch (Java.Lang.RuntimeException) { return false; }
    }

    public static bool CanDecodeHdr(Func<Display?> display)
    {
        if (!HdrOutput(display)) return false;
        try
        {
            using var codec = FindDecoder(HevcMime, 640, 360, hdr: true);
            return codec is not null;
        }
        catch (Java.Lang.RuntimeException) { return false; }
    }

    static MediaCodecInfo? FindDecoder(string mime, int width, int height, bool hdr = false)
    {
        using var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        foreach (var info in list.GetCodecInfos() ?? [])
        {
            if (info.IsEncoder || !info.IsHardwareAccelerated ||
                info.GetSupportedTypes()?.Contains(mime, StringComparer.OrdinalIgnoreCase) != true)
                continue;
            var capabilities = info.GetCapabilitiesForType(mime);
            if (hdr && capabilities?.ProfileLevels?.Any(p => p.Profile is
                MediaCodecProfileType.Hevcprofilemain10hdr10 or MediaCodecProfileType.Hevcprofilemain10hdr10plus) != true)
                continue;
            if (capabilities?.VideoCapabilities?.IsSizeSupported(width, height) == true)
                return info;
        }
        return null;
    }

    public string ActiveCodecName => activeCodecName;

    static string FormatCodecLabel(MediaCodec codec, bool? hardwareEncoded, bool hdr) => (codec, hardwareEncoded, hdr) switch
    {
        (MediaCodec.Av1, true, _) => "AV1 (HW)",
        (MediaCodec.Av1, false, _) => "AV1 (SW)",
        (MediaCodec.Av1, null, _) => "AV1",
        (MediaCodec.Hevc, true, true) => "H.265 Main10 HDR (HW)",
        (MediaCodec.Hevc, false, true) => "H.265 Main10 HDR (SW)",
        (MediaCodec.Hevc, null, true) => "H.265 Main10 HDR",
        (MediaCodec.Hevc, true, false) => "H.265 (HW)",
        (MediaCodec.Hevc, false, false) => "H.265 (SW)",
        (MediaCodec.Hevc, null, false) => "H.265",
        (MediaCodec.H264, true, _) => "H.264 (HW)",
        (MediaCodec.H264, false, _) => "H.264 (SW)",
        (MediaCodec.H264, null, _) => "H.264",
        (MediaCodec.H264444, true, _) => "H.264 4:4:4 (HW)",
        (MediaCodec.H264444, false, _) => "H.264 4:4:4 (SW)",
        (MediaCodec.H264444, null, _) => "H.264 4:4:4",
        (_, true, _) => $"{codec} (HW)",
        (_, false, _) => $"{codec} (SW)",
        _ => codec.ToString()
    };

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
                if (frame.HevcHdr && hdrRejected) return;
                if (frame.HevcHdr && frame.KeyFrame && !HevcHdrFormat.IsMain10Pq(frame.Data))
                {
                    RejectHdr();
                    return;
                }
                bool needsConfigure = decoder is null || configuredHdr != frame.HevcHdr ||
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
                    if (needsConfigure && generationChanged && decoder is not null && !frame.HevcHdr && !configuredHdr && frame.KeyFrame &&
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
                    RecoverLocked(frame.Codec, frame.HevcHdr);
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
                RecoverLocked(frame.Codec, frame.HevcHdr);
            }
            catch (Exception error) when (frame.Codec is MediaCodec.Hevc or MediaCodec.Av1 &&
                error is NotSupportedException or InvalidDataException or Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException or Java.IO.IOException)
            {
                RecoverLocked(frame.Codec, frame.HevcHdr);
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

    void RejectHdr()
    {
        if (hdrRejected) return;
        hdrRejected = true;
        ReleaseDecoderLocked();
        onHdrRejected();
    }

    void RecoverLocked(MediaCodec codec, bool hdr = false)
    {
        if (hdr || configuredHdr) { RejectHdr(); return; }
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
        if (frame.HevcHdr && !HdrOutput(display)) throw new NotSupportedException("HDR display unavailable");
        using var candidate = FindDecoder(mime, width, height, frame.HevcHdr)
            ?? throw new NotSupportedException($"No hardware {frame.Codec} decoder supports {width}x{height}");

        using var format = MediaFormat.CreateVideoFormat(mime, width, height);
        if (frame.HevcHdr)
        {
            format.SetInteger(MediaFormat.KeyProfile, (int)MediaCodecProfileType.Hevcprofilemain10hdr10);
            format.SetInteger("color-standard", 6); // BT.2020
            format.SetInteger("color-transfer", 6); // ST 2084
            format.SetInteger("color-range", 2); // limited
        }
        format.SetInteger(MediaFormat.KeyMaxInputSize, Math.Max(2 * 1024 * 1024, width * height));
        format.SetInteger(MediaFormat.KeyPriority, 0); // Realtime priority
        var capabilities = candidate.GetCapabilitiesForType(mime);
        if (!frame.HevcHdr && !disableAdaptive && capabilities?.IsFeatureSupported("adaptive-playback") == true)
        {
            format.SetInteger("max-width", width);
            format.SetInteger("max-height", height);
            adaptiveWidth = width;
            adaptiveHeight = height;
        }

        bool lowLatency = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && capabilities?.IsFeatureSupported("low-latency") == true)
        {
            format.SetInteger(MediaFormat.KeyLowLatency, 1);
            lowLatency = true;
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
            configuredHdr = frame.HevcHdr;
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
        long deadlineStart = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(deadlineStart) < TimeSpan.FromMilliseconds(250))
        {
            ct.ThrowIfCancellationRequested();
            int index = codec.DequeueInputBuffer(4000);
            if (index < 0)
            {
                diagnostics.InputWait();
                DrainOutputLocked(codec);
                if (decoder is null) return false;
                continue;
            }

            diagnostics.Add("input_wait", Stopwatch.GetElapsedTime(deadlineStart).TotalMilliseconds);
            using var input = codec.GetInputBuffer(index);
            if (input is null) return false;
            input.Clear();
            int length = frame.Data.Length;
            if (length > input.Remaining())
                throw new InvalidDataException("Frame exceeds MediaCodec input buffer capacity.");
            if (input.IsDirect)
            {
                IntPtr ptr = input.GetDirectBufferAddress();
                if (ptr != IntPtr.Zero && length <= input.Capacity())
                {
                    Marshal.Copy(frame.Data, 0, ptr, length);
                    input.Position(0);
                    input.Limit(length);
                }
                else
                {
                    input.Put(frame.Data);
                }
            }
            else
            {
                input.Put(frame.Data);
            }
            long ptsUs = frame.Timestamp100Ns / 10;
            codec.QueueInputBuffer(index, 0, length, ptsUs, MediaCodecBufferFlags.None);
            if (configuredCodec is MediaCodec.Hevc or MediaCodec.Av1 && hevcPendingSince == 0)
                hevcPendingSince = Stopwatch.GetTimestamp();
            while (submittedAt.Count >= 64 && submittedOrder.Count > 0)
                submittedAt.Remove(submittedOrder.Dequeue());
            if (submittedAt.Count >= 64)
            {
                foreach (long key in submittedAt.Keys)
                {
                    submittedAt.Remove(key);
                    break;
                }
            }
            if (submittedOrder.Count > 128)
            {
                while (submittedOrder.Count > 0 && !submittedAt.ContainsKey(submittedOrder.Peek()))
                    submittedOrder.Dequeue();
            }
            submittedAt[ptsUs] = new SubmittedFrame(
                Stopwatch.GetTimestamp(),
                frame.Codec, frame.Sequence, frame.Timestamp100Ns, frame.Width, frame.Height,
                frame.KeyFrame, frame.HardwareEncoded, frame.CaptureMicroseconds, frame.EncodeMicroseconds,
                frame.DisplayGeneration, frame.VideoGeneration, frame.HevcHdr);
            submittedOrder.Enqueue(ptsUs);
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
            if (index == (int)MediaCodecInfoState.OutputFormatChanged)
            {
                if (configuredHdr)
                {
                    using var output = codec.OutputFormat;
                    if (output.GetInteger("color-standard", 0) != 6 || output.GetInteger("color-transfer", 0) != 6 ||
                        output.GetInteger("color-range", 0) != 2)
                    {
                        RejectHdr();
                        return;
                    }
                }
                continue;
            }
            if (index < 0) break;

            bool render = bufferInfo.Size > 0;
            if (submittedAt.TryGetValue(bufferInfo.PresentationTimeUs, out var prior) &&
                prior.VideoGeneration != configuredVideoGeneration)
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
                string codecLabel = FormatCodecLabel(known ? submitted.Codec : configuredCodec,
                    known ? submitted.HardwareEncoded : null, configuredHdr);
                telemetry.RecordDecodedAndPresented(ms, codecLabel);
                diagnostics.Output(Stopwatch.GetElapsedTime(outputReady, surfaceSubmitted).TotalMilliseconds);
                if (known) diagnostics.Add("submit_to_output", ms);
                if (known) diagnostics.Add("decoder_output_ready", Stopwatch.GetElapsedTime(submitted.Timestamp, outputReady).TotalMilliseconds);
                if (known) onPresented(submitted.ToMetadataFrame());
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
                if (configuredHdr && Stopwatch.GetElapsedTime(displayChecked).TotalSeconds >= 1)
                {
                    displayChecked = Stopwatch.GetTimestamp();
                    if (!HdrOutput(display)) { RejectHdr(); return; }
                }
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
        configuredHdr = false;
        configuredCodec = default;
        hevcPendingSince = 0;
        configuredWidth = 0;
        adaptiveTrial = false;
        adaptiveWidth = adaptiveHeight = 0;
        configuredHeight = 0;
        configuredVideoGeneration = 0;
        configuredDisplayGeneration = 0;
        configuredSps = []; configuredPps = []; submittedAt.Clear(); submittedOrder.Clear();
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
