using System.Diagnostics;
using Android.Media;
using Android.OS;
using Android.Views;
using RelaxDesk.Core.Media;
using RelaxDesk.Mobile.Media;
using PlatformCodec = Android.Media.MediaCodec;

namespace RelaxDesk.Mobile;

/// <summary>
/// Continuous, low-latency hardware H.264 decoder rendering directly to an Android Surface.
/// Zero Bitmap creation and zero CPU pixel readback on the presentation path.
/// </summary>
internal sealed class LiveAvcDecoder : IDisposable
{
    const string Mime = "video/avc";
    readonly object surfaceLock = new();
    readonly AndroidPipelineTelemetry telemetry;
    readonly AndroidPipelineDiagnostics diagnostics;
    readonly Action onRecoveryNeeded;
    readonly Action<MediaFrame> onPresented;
    readonly PlatformCodec.BufferInfo bufferInfo = new();

    Surface? activeSurface;
    PlatformCodec? decoder;
    string activeCodecName = "-";
    int configuredWidth;
    int configuredHeight;
    int configuredVideoGeneration;
    long configuredDisplayGeneration;
    byte[] configuredSps = [], configuredPps = [];
    readonly Dictionary<long, (long Timestamp, MediaFrame Frame)> submittedAt = new();
    bool disposed;

    public LiveAvcDecoder(AndroidPipelineTelemetry telemetry, AndroidPipelineDiagnostics diagnostics, Action onRecoveryNeeded, Action<MediaFrame> onPresented)
    {
        this.telemetry = telemetry;
        this.diagnostics = diagnostics;
        this.onRecoveryNeeded = onRecoveryNeeded;
        this.onPresented = onPresented;
    }

    public string ActiveCodecName => activeCodecName;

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
                                      configuredVideoGeneration != frame.VideoGeneration ||
                                      configuredWidth != frame.Width ||
                                      configuredHeight != frame.Height;

                byte[] sps = [], pps = [];
                if (needsConfigure || queued.Action == FrameAction.Reconfigure)
                {
                    if (!AvcAccessUnit.TryGetCodecSpecificData(frame.Data, out sps, out pps))
                    { onRecoveryNeeded(); return; }
                    needsConfigure |= !sps.AsSpan().SequenceEqual(configuredSps) || !pps.AsSpan().SequenceEqual(configuredPps);
                }

                if (needsConfigure)
                {
                    long configureStarted = Stopwatch.GetTimestamp();
                    ConfigureDecoderLocked(surface, frame.Width, frame.Height, sps, pps);
                    diagnostics.Add("configure", Stopwatch.GetElapsedTime(configureStarted).TotalMilliseconds);
                    diagnostics.Configured();
                    configuredVideoGeneration = frame.VideoGeneration;
                    configuredDisplayGeneration = frame.DisplayGeneration;
                    configuredSps = sps; configuredPps = pps;
                }

                if (decoder is null) return;

                if (!SubmitInputLocked(decoder, frame, ct))
                {
                    // Decoder input remained stalled; reset and request a fresh IDR.
                    ReleaseDecoderLocked();
                    onRecoveryNeeded();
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
                    global::Android.Util.Log.Warn("RelaxDeskCodec", $"LiveAvcDecoder error ({ex.ErrorCode}): {ex.DiagnosticInfo}");
#else
                _ = ex;
#endif
                diagnostics.Recovery();
                ReleaseDecoderLocked();
                onRecoveryNeeded();
            }
        }
    }

    void ConfigureDecoderLocked(Surface surface, int width, int height, byte[] sps, byte[] pps)
    {
        ReleaseDecoderLocked();

        using var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        var candidate = list.GetCodecInfos()!
            .Where(info => !info.IsEncoder && info.IsHardwareAccelerated &&
                           info.GetSupportedTypes()!.Contains(Mime, StringComparer.OrdinalIgnoreCase))
            .FirstOrDefault(info => info.GetCapabilitiesForType(Mime)?.VideoCapabilities?.IsSizeSupported(width, height) == true)
            ?? throw new NotSupportedException($"No hardware H.264 decoder supports {width}x{height}");

        using var format = MediaFormat.CreateVideoFormat(Mime, width, height);
        format.SetInteger(MediaFormat.KeyMaxInputSize, Math.Max(2 * 1024 * 1024, width * height));
        format.SetInteger(MediaFormat.KeyPriority, 0); // Realtime priority

        bool lowLatency = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var caps = candidate.GetCapabilitiesForType(Mime);
            if (caps?.IsFeatureSupported("low-latency") == true)
            {
                format.SetInteger(MediaFormat.KeyLowLatency, 1);
                lowLatency = true;
            }
        }

        using var spsBuf = Java.Nio.ByteBuffer.Wrap(sps)!;
        using var ppsBuf = Java.Nio.ByteBuffer.Wrap(pps)!;
        format.SetByteBuffer("csd-0", spsBuf);
        format.SetByteBuffer("csd-1", ppsBuf);

        var codec = PlatformCodec.CreateByCodecName(candidate.Name!);
        try
        {
            codec.Configure(format, surface, null, MediaCodecConfigFlags.None);
            codec.Start();
            decoder = codec;
            activeCodecName = candidate.Name ?? "hw-avc";
            configuredWidth = width;
            configuredHeight = height;
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Info("RelaxDesk", $"MediaCodec configured: {activeCodecName} {width}x{height} low_latency={lowLatency}");
        }
        catch
        {
            try { codec.Release(); } catch { }
            codec.Dispose();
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
                throw new InvalidDataException("AVC frame exceeds MediaCodec input buffer capacity.");
            input.Put(frame.Data);
            codec.QueueInputBuffer(index, 0, frame.Data.Length, frame.Timestamp100Ns / 10, MediaCodecBufferFlags.None);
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
            long outputReady = Stopwatch.GetTimestamp();
            codec.ReleaseOutputBuffer(index, render);
            if (render)
            {
                long surfaceSubmitted = Stopwatch.GetTimestamp();
                bool known = submittedAt.Remove(bufferInfo.PresentationTimeUs, out var submitted);
                double ms = known ? Stopwatch.GetElapsedTime(submitted.Timestamp, surfaceSubmitted).TotalMilliseconds : 0;
                telemetry.RecordDecodedAndPresented(ms, activeCodecName);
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
            try { DrainOutputLocked(decoder); }
            catch (PlatformCodec.CodecException)
            {
                diagnostics.Recovery();
                ReleaseDecoderLocked();
                onRecoveryNeeded();
            }
        }
    }

    void ReleaseDecoderLocked()
    {
        var codec = decoder;
        decoder = null;
        configuredWidth = 0;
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
