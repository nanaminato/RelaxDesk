using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Media;
using RelaxDesk.Core.Protocol;
using RelaxDesk.Core.Transport;
using RelaxDesk.Host.Diagnostics;
using RelaxDesk.Session.AdminInput;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Media;
using RelaxDesk.Windows.Session;
using RelaxDesk.Windows.Verification;

namespace RelaxDesk.Host.Media;

internal static partial class VideoHostSession
{
    private static string? BlurLabScene(string backend)
    {
        if (backend != "test-clipboard-files") return null;
        string? scene = Environment.GetEnvironmentVariable("RD_VIDEO_BLUR_SCENE");
        return scene is "M" or "S" ? scene : null;
    }

    private sealed record ProducerOptions(
        LatestQueue<QueuedFrame> Queue,
        string Backend,
        string[] Capabilities,
        Func<bool> RequestedKeyFrame,
        Func<bool> ReliableVideo,
        Func<bool> WaitForViewer,
        Action<string, long, Exception> Failed,
        CancellationToken Cancellation,
        WindowsDisplaySelection? DisplaySelection,
        HostDisplaySession? Displays,
        Action<DisplaySessionInfo, bool> DisplayChanged,
        Action ReleaseInput,
        bool CommonClock = false,
        HostVideoSettings? Video = null,
        Action<Packet>? VideoChanged = null,
        Func<int, (int Bitrate, bool QueueOnly)>? BitrateTarget = null,
        DesktopElevationPause? DesktopPause = null,
        bool CompressPointer = false,
        ServiceDesktopConnection? ServiceDesktop = null,
        Action<long, long>? DesktopChanged = null,
        Action<PointerObservation>? PointerUpdated = null,
        H264444Codec? HighChroma = null,
        Hevc444Codec? Hevc444 = null,
        bool RequireBitrateTarget = false,
        VideoEncoderPreference EncoderPreference = VideoEncoderPreference.Auto,
        int GopSeconds = 0,
        bool QsvIntraRefresh = false,
        VideoRateControlPreference RateControl = VideoRateControlPreference.Auto,
        int QualityQp = 0,
        AutoCodecPriority CodecPriority = AutoCodecPriority.Av1HevcH264,
        EncoderPolicyApplied EncoderPolicy = EncoderPolicyApplied.None,
        Action<Packet>? ReportEncoder = null,
        Action<long, long>? ReportQueueWait = null,
        ChromaCapturePacer? ChromaPacer = null,
        bool ReportCaptureSize = false,
        Func<long>? ReadPauseRevision = null,
        Func<bool>? AllowHdr = null,
        Func<bool>? DisableHevc = null,
        Func<bool>? DisableAv1 = null,
        Action<long, long>? ReportProgress = null,
        ProducerWatchdog? Watchdog = null,
        Func<bool>? RefreshPending = null,
        Func<long>? LastWritten = null,
        string? StaticProbeGroup = null,
        bool PaceDatagrams = false,
        Func<bool>? PathChanging = null,
        Func<long>? RecoveryAttempt = null);

    private struct DxgiDamageCounters
    {
        public long Frames, Empty, Full, Move, RepeatedTime;
        public long DesktopChanges, PointerOnly, UnknownChanges, IdlePolls;
        public long PointerBytes, WirePointerBytes;
        public ulong CopiedPixels, FullEquivalentPixels;
        public long RegionCopies, FullCopies;
        public long LastTimestamp;

        public DxgiDamageCounters() => LastTimestamp = long.MinValue;

        public CaptureChangeKind RecordFrame(CapturedFrame frame, ProducerWatchdog? watchdog)
        {
            var metadata = frame.Metadata;
            Frames++;
            var changeKind = metadata.Classify(LastTimestamp == long.MinValue ? 0 : LastTimestamp);
            switch (changeKind)
            {
                case CaptureChangeKind.DesktopChanged: DesktopChanges++; break;
                case CaptureChangeKind.PointerOnly: PointerOnly++; break;
                default: UnknownChanges++; break;
            }
            if (frame.CopyPixels > 0)
            {
                ulong full = (ulong)frame.Width * (ulong)frame.Height;
                CopiedPixels += frame.CopyPixels;
                FullEquivalentPixels += full;
                if (frame.CopyPixels < full) RegionCopies++;
                else FullCopies++;
            }
            PointerBytes += metadata.PointerShape.Length;
            if (metadata.Timestamp == LastTimestamp) RepeatedTime++;
            LastTimestamp = metadata.Timestamp;
            if (metadata.MoveRectangles.Length != 0) Move++;
            watchdog?.Enter("dirty-rectangles");
            var dirty = metadata.DirtyRectangles.AsSpan();
            if (dirty.IsEmpty) Empty++;
            for (int offset = 0; offset + 16 <= dirty.Length; offset += 16)
            {
                if (BinaryPrimitives.ReadInt32LittleEndian(dirty[offset..]) == 0 &&
                    BinaryPrimitives.ReadInt32LittleEndian(dirty[(offset + 4)..]) == 0 &&
                    BinaryPrimitives.ReadInt32LittleEndian(dirty[(offset + 8)..]) == frame.Width &&
                    BinaryPrimitives.ReadInt32LittleEndian(dirty[(offset + 12)..]) == frame.Height)
                {
                    Full++;
                    break;
                }
            }
            return changeKind;
        }

        public readonly void LogSummary()
        {
            if (Frames != 0 || IdlePolls != 0)
                HostSessionLog.Write($"dxgi_changes frames={Frames} desktop_changed={DesktopChanges} pointer_only={PointerOnly} unknown_change={UnknownChanges} idle_polls={IdlePolls} no_dirty={Empty} full_dirty={Full} with_moves={Move} repeated_present_time={RepeatedTime} pointer_bytes={PointerBytes} encoded_pointer_bytes={WirePointerBytes}");
            if (FullEquivalentPixels != 0)
                HostSessionLog.Write($"dxgi_surface_copy region_frames={RegionCopies} full_frames={FullCopies} copied_pixels={CopiedPixels} full_equivalent_pixels={FullEquivalentPixels}");
        }
    }

    private struct EncodedBitrateWindow
    {
        private long _started, _bytes, _keyBytes;
        private int _frames, _keyFrames, _sampledBitrate, _viewerRequests, _queueForces, _cached;

        public void Observe(int configuredBitrate, int payloadLength, bool keyFrame, bool viewerRequested, bool queueForced, bool cached)
        {
            long now = Stopwatch.GetTimestamp();
            if (_sampledBitrate != configuredBitrate || _started == 0)
            {
                _sampledBitrate = configuredBitrate;
                Reset(now);
            }
            _bytes += payloadLength;
            ++_frames;
            if (cached) ++_cached;
            if (viewerRequested) ++_viewerRequests;
            if (queueForced) ++_queueForces;
            if (keyFrame) { ++_keyFrames; _keyBytes += payloadLength; }
            double elapsed = Stopwatch.GetElapsedTime(_started, now).TotalSeconds;
            if (elapsed >= 2)
            {
                HostSessionLog.WriteSample($"adaptive_bitrate_output configured={_sampledBitrate} encoded_bps={(long)(8 * _bytes / elapsed)} frames={_frames} window_ms={(long)(elapsed * 1000)} bytes={_bytes} key_frames={_keyFrames} key_bytes={_keyBytes} viewer_key_requests={_viewerRequests} queue_drop_forces={_queueForces} cached={_cached}");
                Reset(now);
            }
        }

        private void Reset(long now)
        {
            _started = now;
            _bytes = _keyBytes = 0;
            _frames = _keyFrames = _viewerRequests = _queueForces = _cached = 0;
        }
    }

    private sealed class EncoderStatusReporter(
        Action<Packet> reportEncoder,
        int gopSeconds,
        VideoRateControlPreference requestedRateControl,
        EncoderPolicyApplied encoderPolicy,
        bool reportCaptureSize)
    {
        private readonly EncoderRateMode _requestedRateMode = requestedRateControl switch
        {
            VideoRateControlPreference.ConstrainedVariableBitrate => EncoderRateMode.ConstrainedVariableBitrate,
            VideoRateControlPreference.ConstantQuality => EncoderRateMode.ConstantQuality,
            _ => EncoderRateMode.ConstantBitrate
        };
        private VideoEncoderStatus? _lastStatus;
        private H264Encoder? _reportedEncoder;
        private string? _reportedName;
        private int? _reportedGopFrames;
        private EncoderRateMode _reportedRateMode = EncoderRateMode.Unknown;
        private int? _reportedQualityQp;

        public void ReportIfChanged(
            MediaFrame packet,
            MediaCodec codec,
            H264Encoder? encoder,
            H264444Codec.Encoder? highChromaEncoder,
            Hevc444Codec.Encoder? hevc444Encoder,
            VideoSettings activeVideo,
            int effectiveFps,
            int configuredBitrate,
            EncoderFallbackReason encoderFallback,
            bool qualityBudgetExceeded,
            bool softwarePacingLimited,
            bool bitratePacingLimited,
            int captureWidth,
            int captureHeight)
        {
            if (packet.VideoGeneration <= 0) return;
            if (!ReferenceEquals(_reportedEncoder, encoder))
            {
                _reportedEncoder = encoder;
                _reportedName = SanitizeEncoderName(encoder?.Name);
                _reportedGopFrames = encoder?.ReadGopFrames();
                _reportedRateMode = encoder?.ReadRateControl()?.Mode switch
                {
                    0 => EncoderRateMode.ConstantBitrate,
                    1 => EncoderRateMode.ConstrainedVariableBitrate,
                    3 => EncoderRateMode.ConstantQuality,
                    _ => EncoderRateMode.Unknown
                };
                _reportedQualityQp = _reportedRateMode == EncoderRateMode.ConstantQuality ? encoder?.ReadQualityQp() : null;
            }
            bool standard = MediaProtocol.IsStandardVideo(codec);
            var rateMode = codec == MediaCodec.H264444 ? EncoderRateMode.ConstantQuality
                : codec == MediaCodec.Hevc444 ? EncoderRateMode.ConstrainedVariableBitrate
                : _reportedRateMode;
            string encoderName = codec == MediaCodec.H264444 ? (highChromaEncoder?.BackendName ?? "libx264rgb")
                : codec == MediaCodec.Hevc444 ? (hevc444Encoder?.BackendName ?? "hevc_444")
                : _reportedName ?? "Deflate";
            int? reportedBitrate = standard && encoder is not null ? configuredBitrate
                : codec == MediaCodec.Hevc444 ? hevc444Encoder?.MaxBitrate : null;
            int? reportedGop = codec == MediaCodec.H264444 ? highChromaEncoder?.GopFrames
                : codec == MediaCodec.Hevc444 ? hevc444Encoder?.GopFrames
                : standard ? _reportedGopFrames : null;
            var baseCodec = VideoEncoderStatusProtocol.BaseCodec(packet.Codec);
            var fallback = MediaProtocol.IsHighChromaVideo(codec) ? EncoderFallbackReason.None : encoderFallback;
            var policy = standard ? encoderPolicy : encoderPolicy & EncoderPolicyApplied.StandardChroma;
            int requestedGop = activeVideo.GopSeconds(gopSeconds);
            bool gopAdjusted = standard && encoder?.UsesQsv != true && requestedGop != 0 &&
                _reportedGopFrames != activeVideo.FramesPerSecond * requestedGop;
            bool rateControlAdjusted = standard && encoder?.UsesQsv != true &&
                requestedRateControl != VideoRateControlPreference.Auto && rateMode != _requestedRateMode;
            int? qualityQp = standard ? _reportedQualityQp : null;
            bool budgetExceeded = standard && qualityBudgetExceeded;
            bool softwarePacing = standard && !packet.HardwareEncoded && softwarePacingLimited;
            int capWidth = reportCaptureSize ? captureWidth : 0;
            int capHeight = reportCaptureSize ? captureHeight : 0;

            if (_lastStatus is { } last &&
                last.Codec == baseCodec &&
                last.Hardware == packet.HardwareEncoded &&
                last.Width == packet.Width &&
                last.Height == packet.Height &&
                last.VideoGeneration == packet.VideoGeneration &&
                last.FrameRateLimit == effectiveFps &&
                last.TargetBitrate == reportedBitrate &&
                last.RateMode == rateMode &&
                last.GopFrames == reportedGop &&
                last.Fallback == fallback &&
                last.Policy == policy &&
                last.GopAdjusted == gopAdjusted &&
                last.RateControlAdjusted == rateControlAdjusted &&
                last.QualityQp == qualityQp &&
                last.QualityBudgetExceeded == budgetExceeded &&
                last.SoftwarePacingLimited == softwarePacing &&
                last.BitratePacingLimited == bitratePacingLimited &&
                last.CaptureWidth == capWidth &&
                last.CaptureHeight == capHeight &&
                string.Equals(last.Name, encoderName, StringComparison.Ordinal))
                return;

            var status = new VideoEncoderStatus(
                baseCodec,
                packet.HardwareEncoded,
                encoderName,
                packet.Width, packet.Height, packet.VideoGeneration, effectiveFps,
                reportedBitrate,
                rateMode,
                reportedGop,
                fallback,
                policy,
                GopAdjusted: gopAdjusted,
                RateControlAdjusted: rateControlAdjusted,
                QualityQp: qualityQp,
                QualityBudgetExceeded: budgetExceeded,
                SoftwarePacingLimited: softwarePacing,
                BitratePacingLimited: bitratePacingLimited,
                CaptureWidth: capWidth,
                CaptureHeight: capHeight);
            _lastStatus = status;
            reportEncoder(new(VideoEncoderStatusProtocol.Kind, packet.Sequence, EncoderStatus: status));
        }
    }

    private static void ReportEncoderRateControl(bool detailed, H264Encoder? current, int target, string stage, bool lab = false)
    {
        if (!detailed || current is null) return;
        if (current.UsesQsv && lab)
        {
            Console.WriteLine($"lab_blur encoder_rate_control encoder={current.Name} instance={current.Instance} target={target} " +
                $"mode=unknown mean=unknown media=unknown gop_frames=unknown stage={stage} snapshot=Live buffer_status=unknown");
            return;
        }
        if (current.ReadRateControl() is not { } control) return;
        string common = $"encoder_rate_control encoder={current.Name} instance={current.Instance} target={target} " +
            $"mode={control.Mode} mean={control.MeanBitrate} media={control.MediaBitrate} mode_status=0x{control.ModeStatus:X8} " +
            $"bitrate_status=0x{control.BitrateStatus:X8} gop_frames={current.ReadGopFrames(diagnostic: lab)?.ToString() ?? "unknown"}";
        void Report(EncoderBufferStage snapshot)
        {
            string fields = current.ReadBuffer(snapshot) is { } b
                ? BlurExperiment.BufferFields(b.Requested, b.SetHr, b.ReadValid != 0 ? b.Readback : null, b.ReadHr)
                : "buffer_status=unknown";
            string message = $"{common} stage={stage} snapshot={snapshot} {fields}";
            if (lab) Console.WriteLine("lab_blur " + message);
            else HostSessionLog.WriteSample(message);
        }
        if (stage is "create" or "prepared" or "rebuild")
        {
            Report(EncoderBufferStage.Initial);
            Report(EncoderBufferStage.Finalized);
        }
        else Report(EncoderBufferStage.Live);
    }

    private static H264Encoder? CreateStandardEncoder(
        ICaptureBackend? capture,
        string backend,
        string[] capabilities,
        int encodedWidth,
        int encodedHeight,
        int fps,
        int desiredBitrate,
        int gopSeconds,
        bool qsvIntraRefresh,
        VideoRateControlPreference activeRateControl,
        int qualityQp,
        VideoEncoderPreference encoderPreference,
        AutoCodecPriority codecPriority,
        bool policyRequiresSoftware,
        bool forceSoftware,
        bool synthetic,
        bool serviceSecure,
        bool simulateQualityFallbackFailure,
        bool qualitySwitchPending,
        bool requireBitrateTarget,
        Func<bool>? disableHevc,
        Func<bool>? disableAv1,
        int? diagnosticBufferMs,
        ref bool hdrCandidate,
        ref bool tryHevc,
        ref bool tryAv1,
        ref MediaCodec codec,
        ref EncoderFallbackReason encoderFallback)
    {
        H264Encoder? encoder = null;
        int qp = activeRateControl == VideoRateControlPreference.ConstantQuality ? qualityQp : 0;
        bool tryHardware = !policyRequiresSoftware && !forceSoftware && backend != "test-software" &&
            !(simulateQualityFallbackFailure && qualitySwitchPending) &&
            encoderPreference != VideoEncoderPreference.SoftwareOnly &&
            (synthetic || serviceSecure || capture is DxgiCaptureBackend || encoderPreference == VideoEncoderPreference.HardwarePreferred);
        codec = MediaCodec.H264;
        if (tryHardware)
        {
            if (hdrCandidate && tryHevc && !serviceSecure && capture is DxgiCaptureBackend dxgi && disableHevc?.Invoke() != true)
            {
                try
                {
                    encoder = new(dxgi, encodedWidth, encodedHeight, hardware: true,
                        fps: fps, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                        qualityQp: qp, hevc: true, hdr: true, diagnosticBufferMs: diagnosticBufferMs);
                    codec = MediaCodec.Hevc;
                }
                catch (Exception error) when (error is ExternalException or EntryPointNotFoundException)
                {
                    hdrCandidate = false;
                    HostSessionLog.Write($"hdr_unavailable fallback=sdr hresult={error.HResult:X8}");
                }
            }
            ReadOnlySpan<MediaCodec> order = codecPriority switch
            {
                AutoCodecPriority.HevcAv1H264 or AutoCodecPriority.HighChromaFirst => [MediaCodec.Hevc, MediaCodec.Av1, MediaCodec.H264],
                AutoCodecPriority.HevcH264 => [MediaCodec.Hevc, MediaCodec.H264],
                AutoCodecPriority.H264Hevc => [MediaCodec.H264, MediaCodec.Hevc],
                _ => [MediaCodec.Av1, MediaCodec.Hevc, MediaCodec.H264]
            };
            foreach (MediaCodec candidate in order)
            {
                if (encoder is not null) break;
                if (candidate == MediaCodec.Av1)
                {
                    if (!tryAv1 || serviceSecure || capture is not DxgiCaptureBackend || disableAv1?.Invoke() == true) continue;
                    try
                    {
                        encoder = new(capture as DxgiCaptureBackend, encodedWidth, encodedHeight, hardware: true,
                            fps: fps, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                            qualityQp: qp, av1: true, diagnosticBufferMs: diagnosticBufferMs);
                        codec = MediaCodec.Av1;
                    }
                    catch (Exception error) when (error is ExternalException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                    {
                        tryAv1 = false;
                        codec = MediaCodec.H264;
                        HostSessionLog.Write($"av1_unavailable fallback={(tryHevc ? "hevc" : "h264")} reason={error.Message}");
                    }
                }
                else if (candidate == MediaCodec.Hevc)
                {
                    if (!tryHevc || serviceSecure || capture is not DxgiCaptureBackend || disableHevc?.Invoke() == true) continue;
                    try
                    {
                        encoder = new(capture as DxgiCaptureBackend, encodedWidth, encodedHeight, hardware: true,
                            fps: fps, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                            qualityQp: qp, hevc: true, diagnosticBufferMs: diagnosticBufferMs, qsvIntraRefresh: qsvIntraRefresh);
                        codec = MediaCodec.Hevc;
                    }
                    catch (Exception error) when (error is ExternalException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                    {
                        tryHevc = false;
                        codec = MediaCodec.H264;
                        HostSessionLog.Write($"hevc_unavailable fallback=h264 reason={error.Message}");
                    }
                }
                else
                {
                    try
                    {
                        encoder = new(capture as DxgiCaptureBackend, encodedWidth, encodedHeight, hardware: true,
                            fps: fps, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                            qualityQp: qp, diagnosticBufferMs: diagnosticBufferMs, qsvIntraRefresh: qsvIntraRefresh && !serviceSecure);
                        codec = MediaCodec.H264;
                    }
                    catch (Exception error) when (error is ExternalException or DllNotFoundException or BadImageFormatException)
                    {
                        encoderFallback = EncoderFallbackReason.HardwareUnavailable;
                        Console.WriteLine($"hardware_encoder_unavailable={error.Message}; trying explicit software H264 fallback");
                    }
                }
            }
        }
        if (encoder?.Hardware == true && encoderFallback == EncoderFallbackReason.HardwareUnavailable)
            encoderFallback = EncoderFallbackReason.None;
        if (encoder is null)
        {
            if (!policyRequiresSoftware && encoderPreference == VideoEncoderPreference.HardwarePreferred && backend == "test-software")
                encoderFallback = EncoderFallbackReason.HardwareUnavailable;
            try
            {
                if (simulateQualityFallbackFailure && qualitySwitchPending)
                    throw new ExternalException("Injected software CBR initialization failure");
                encoder = new(null, encodedWidth, encodedHeight, hardware: false,
                    fps: fps, bitrate: desiredBitrate, gopSeconds: gopSeconds, rateControl: activeRateControl,
                    qualityQp: qp, diagnosticBufferMs: diagnosticBufferMs);
            }
            catch (Exception error) when (!forceSoftware && error is (ExternalException or DllNotFoundException or BadImageFormatException))
            {
                if (requireBitrateTarget || !capabilities.Contains("deflate")) throw;
                Console.WriteLine($"software_encoder_unavailable={error.Message}; codec=deflate");
                codec = MediaCodec.DeflateBgra;
                encoderFallback = EncoderFallbackReason.SoftwareUnavailable;
            }
        }
        return encoder;
    }

    private static void DisposeCaptureAndEncoder(ref H264Encoder? encoder, ref ICaptureBackend? capture)
    {
        var oldEncoder = encoder; encoder = null;
        var oldCapture = capture; capture = null;
        try { oldEncoder?.Dispose(); }
        finally { oldCapture?.Dispose(); }
    }

    // Keep this large orchestration loop on the quick JIT path.
    // Optimizing it on entry or at a loop backedge can block video for seconds.
    // The capture and codec calls remain independently optimized.
    [MethodImpl(MethodImplOptions.NoOptimization)]
    private static void Produce(ProducerOptions options)
    {
        var queue = options.Queue;
        var backend = options.Backend;
        var capabilities = options.Capabilities;
        var requestedKeyFrame = options.RequestedKeyFrame;
        var failed = options.Failed;
        var ct = options.Cancellation;
        var displaySelection = options.DisplaySelection;
        var displays = options.Displays;
        var releaseInput = options.ReleaseInput;
        var commonClock = options.CommonClock;
        var video = options.Video;
        var videoChanged = options.VideoChanged;
        var bitrateTarget = options.BitrateTarget;
        var desktopPause = options.DesktopPause;
        var serviceDesktop = options.ServiceDesktop;
        var publisher = new DisplayPublisher(options.DisplayChanged, serviceDesktop is null ? null : options.DesktopChanged);
        var pointerUpdated = options.PointerUpdated;
        var highChroma = options.HighChroma;
        var hevc444 = options.Hevc444;
        var requireBitrateTarget = options.RequireBitrateTarget;
        var encoderPreference = options.EncoderPreference;
        var gopSeconds = options.GopSeconds;
        var rateControl = options.RateControl;
        var qualityQp = options.QualityQp;
        var codecPriority = options.CodecPriority;
        var encoderPolicy = options.EncoderPolicy;
        var reportQueueWait = options.ReportQueueWait;
        var chromaPacer = options.ChromaPacer;
        var readPauseRevision = options.ReadPauseRevision;
        var disableHevc = options.DisableHevc;
        var disableAv1 = options.DisableAv1;
        var reportProgress = options.ReportProgress;
        var watchdog = options.Watchdog;

        long desktopEpoch = serviceDesktop?.Epoch ?? 0;
        int configuredBitrate = 0, rejectedBitrate = 0, bitrateStatus = 0;
        var rebuildPolicy = new BitrateRebuildPolicy();
        long lastBitrateRebuild = 0;
        var bitrateWindow = new EncodedBitrateWindow();
        bool awaitBitrateKeyFrame = false;
        bool staticProbe = options.StaticProbeGroup is not null;
        string? blurScene = BlurLabScene(backend);
        var labChart = blurScene is null ? null : new PeriodicBlurChart(false);
        long stopUntil = 0;
        var writes = options.PaceDatagrams ? new VideoWriteBarrier() : null;
        VideoWriteBarrier? barrier = null;
        long keyAttempt = 0;
        long writeWaitTicks = 0;
        bool measureEncodedBitrate = labChart is not null || staticProbe || DiagnosticLogSetting.Host.Detailed;
        bool synthetic = backend.StartsWith("test-", StringComparison.Ordinal);
        bool pointerSync = pointerUpdated is not null;
        int syntheticPointerStep = 0;
        long nextSyntheticPointerMs = 0;
        long pointerEpoch = 0;
        long CurrentDisplayGeneration() => displays?.Version is > 0 ? displays.Switch.Generation : 0;
        void ResetPointer() => pointerUpdated?.Invoke(new(null, CurrentDisplayGeneration(), ++pointerEpoch, "reset"));

        ICaptureBackend? capture = null;
        H264Encoder? encoder = null;
        bool measureChromaCpu = backend == "test-h264-444-backpressure";
        string? qualityFallbackFixture = backend == "test-quality-budget"
            ? Environment.GetEnvironmentVariable("RELAXDESK_TEST_CBR_INIT_FAILURE") : null;
        bool simulateQualityFallbackFailure = qualityFallbackFixture is "1" or "oversized";
        int initialChromaBitrate = video?.Current.Bitrate ?? H264444Codec.DefaultMaxBitrate;
        int initialChromaFps = video?.Current.FramesPerSecond ?? 60;
        using var highChromaEncoder = highChroma?.CreateEncoder(measureChromaCpu, capabilities.Contains(MediaProtocol.H264444SixThreads),
            shortGop: capabilities.Contains(MediaProtocol.H264444ShortGop), targetBitrate: initialChromaBitrate);
        using var hevc444Encoder = hevc444?.CreateEncoder(targetBitrate: initialChromaBitrate, fps: initialChromaFps);
        bool hybridTextRefinement = capabilities.Contains(MediaProtocol.HybridTextRefinement);
        bool hybridRefined = false, needKeyFrameAfterRefine = false;

        var clock = Stopwatch.StartNew();
        long sequence = 0, previousDrops = 0;
        int encoderSourceWidth = 0, encoderSourceHeight = 0;
        var recovery = new PipelineRecovery();
        bool injectedCaptureLoss = false, injectedTopologyRace = false;
        MediaCodec codec = backend is not ("test-deflate" or "test-oversized-udp" or "test-microphone") && capabilities.Contains("h264")
            ? MediaCodec.H264 : MediaCodec.DeflateBgra;
        MediaCodec preferredCodec = codec;
        bool hdrFailed = false;
        bool tryHevc = codec == MediaCodec.H264 && capabilities.Contains(MediaProtocol.Hevc);
        bool tryAv1 = codec == MediaCodec.H264 && capabilities.Contains(MediaProtocol.Av1);
        bool losslessTiles = capabilities.Contains(LosslessRgbTiles.Capability);
        bool losslessDelta = capabilities.Contains(LosslessRgbDelta.Capability);

        var encodeMetrics = new PipelineMetrics();
        long uploaded = 0; uint accepted = 0; int gpuSamples = 0;
        var dxgiCounters = new DxgiDamageCounters();
        int idlePolls = 0;
        long captureCount = 0;
        var pointerEncoder = options.CompressPointer ? new CaptureMetadataCodec.PointerEncoder() : null;
        long nextTopologyProbe = 0, nextQueueKeyFrame = 0;
        bool queueKeyFramePending = false;
        string stage = "capture-init";
        Exception? producerFailure = null;
        bool forceSoftware = false, forceNextKeyFrame = false, inServiceSecure = false;
        H264Encoder.Preparation? preparing = null;
        (VideoSettings Settings, DxgiCaptureBackend Capture, MediaCodec Codec, int Width, int Height) warmKey = default;
        int warmBitrate = 0;
        long warmStarted = 0, warmSequence = 0;
        var activeVideo = video?.Current ?? VideoSettingsProtocol.Default;
        int EffectiveGop(VideoSettings settings)
        {
            int seconds = settings.GopSeconds(gopSeconds);
            return seconds != 0 ? seconds : options.ReliableVideo() ? 30 : 0;
        }
        bool qsvFailed = false;
        bool PreferQsv(VideoSettings settings) => options.QsvIntraRefresh && !qsvFailed &&
            settings.GopSeconds(gopSeconds) >= 30 &&
            rateControl is VideoRateControlPreference.Auto or VideoRateControlPreference.ConstantBitrate;
        var pacer = new VideoFramePacer();
        int videoKeyAttempts = 0;
        using var frameWait = new VideoFrameWait(ct);
        bool bitrateOnlySettingsChange = false;
        var softwareEncodeRate = new SoftwareEncodeRate();
        long videoSettingsApplyStarted = 0;
        double videoSettingsEncoderInitMs = 0;
        int pendingStaticSettleFrames = 0;
        long refinementKey = 0;
        long lastInputTime = -1, firstOutputInstance = 0;
        var windows = measureEncodedBitrate ? new KeyFrameWindow(staticProbe ? Console.WriteLine : HostSessionLog.WriteSample) : null;
        string? group = options.StaticProbeGroup ?? Environment.GetEnvironmentVariable("RD_VIDEO_BLUR");
        // F is restricted to the synthetic stop fixture. It isolates the cost
        // of requiring the idle queue's sole key to have completed its write.
        bool pipelineLabKey = blurScene == "S" && group == "F";
        var experiment = BlurExperiment.Select(pipelineLabKey ? "B" : group,
            measureEncodedBitrate, gopSeconds, activeVideo.Bitrate, rateControl, hybridTextRefinement);
        int? BufferOption(bool secure, int ceiling) => !measureEncodedBitrate ? null :
            secure || ceiling != 20_000_000 ? 0 : experiment.BufferMs;
        void CancelExtra() => BlurExperiment.Cancel(ref refinementKey, ref pendingStaticSettleFrames);
        bool Current(long display, long pause) =>
            (displays is null || displays.Switch.Generation == display && displays.Switch.Pending is null &&
                displays.Switch.Configured && !displays.NeedsRefresh) &&
            (video is null || video.Pending is null && video.Current.Generation == activeVideo.Generation) &&
            (readPauseRevision?.Invoke() ?? 0) == pause &&
            desktopPause?.IsPaused != true && options.RefreshPending?.Invoke() != true && options.PathChanging?.Invoke() != true &&
            queue.Dropped == previousDrops && !queueKeyFramePending;
        if (measureEncodedBitrate)
            HostSessionLog.WriteSample($"encoder_experiment extra_frames={experiment.ExtraFrames} buffer_ms={experiment.BufferMs} gop_seconds={gopSeconds} ceiling={activeVideo.Bitrate} fps={activeVideo.FramesPerSecond} rate={rateControl} hybrid={hybridTextRefinement}");
        var refinementTest = backend == "test-clipboard-files"
            ? Environment.GetEnvironmentVariable("RD_VIDEO_SETTLE") : null;
        bool scripted = labChart is not null || staticProbe || refinementTest is "6" or "2";
        bool chart = backend == "test-clipboard-files" && Environment.GetEnvironmentVariable("RD_VIDEO_QUALITY") == "2";
        bool recoveryGuard = scripted && Environment.GetEnvironmentVariable("RD_VIDEO_RECOVERY_GUARD") == "1";
        int motionSamples = 0;
        long motionStart = -1;
        bool limitRefinement = !hybridTextRefinement && (scripted ? refinementTest == "2" :
            Environment.GetEnvironmentVariable("RELAXDESK_STATIC_REFINEMENT_BUDGET") == "1");
        int firstSettleBytes = 0;
        long lastRecoveryMs = -1000;
        CapturedFrame? staticFrame = null;
        byte[]? readbackBuffer = null;
        DxgiCaptureBackend? colorSource = null;

        var statusReporter = options.ReportEncoder is null
            ? null : new EncoderStatusReporter(options.ReportEncoder, gopSeconds, rateControl, encoderPolicy, options.ReportCaptureSize);
        var activeRateControl = rateControl;
        var qualityBudget = rateControl == VideoRateControlPreference.ConstantQuality ? new QualityVideoBudget() : null;
        H264Encoder? budgetEncoder = null;
        bool enforceQualityBudget = false, qualityBudgetExceeded = false, qualitySwitchPending = false;
        int qualitySwitchAttempts = 0;
        var encoderFallback = EncoderFallbackReason.None;
        var unreportedRuntimeFallback = EncoderFallbackReason.None;
        watchdog?.BindProducer();
        long capturePauseRevision = 0;
        bool policyRequiresSoftware = encoderPolicy.HasFlag(EncoderPolicyApplied.SoftwareOnly);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                watchdog?.Enter("iteration");
                if (refinementKey != 0 && (forceNextKeyFrame || desktopPause?.IsPaused == true ||
                    video?.Pending is not null || displays?.Switch.Pending is not null || displays?.NeedsRefresh == true))
                    CancelExtra();
                if (desktopPause?.IsPaused == true)
                {
                    DisposeCaptureAndEncoder(ref encoder, ref capture);
                    forceNextKeyFrame = true;
                    ResetPointer();
                    watchdog?.Enter("desktop-pause");
                    desktopPause.CaptureParked();
                    ct.WaitHandle.WaitOne(25);
                    continue;
                }
                long pauseRevision = readPauseRevision?.Invoke() ?? 0;
                if (pauseRevision < 0)
                {
                    CancelExtra();
                    watchdog?.Enter("video-pause");
                    ct.WaitHandle.WaitOne(10);
                    continue;
                }
                if (pauseRevision != capturePauseRevision)
                {
                    capturePauseRevision = pauseRevision;
                    forceNextKeyFrame = true;
                }
                ServiceDesktopFrame? serviceFrame = null;
                bool pacedServiceSecure = false;
                try
                {
                    if (watchdog?.TakeReopen() == true)
                    {
                        CancelExtra();
                        watchdog.Enter("reopen");
                        DisposeCaptureAndEncoder(ref encoder, ref capture);
                        pointerEpoch++;
                        pendingStaticSettleFrames = 0;
                        forceNextKeyFrame = true;
                        HostSessionLog.Write($"producer_reopen sequence={sequence}");
                    }
                    double serviceCaptureMs = 0;
                    if (serviceDesktop is not null)
                    {
                        if (displaySelection is null)
                        {
                            watchdog?.Enter("service-topology");
                            var observed = displays!.CurrentTopology();
                            displays.Observe(observed, releaseInput);
                            if (displays.NeedsRefresh)
                            {
                                pointerEpoch++;
                                var refreshed = displays.TryRefresh(observed);
                                if (refreshed is null) { ct.WaitHandle.WaitOne(250); continue; }
                                displaySelection = displays.Active;
                                publisher.Publish(refreshed, true, desktopEpoch);
                                if (refreshed.Unavailable) ResetPointer();
                            }
                            if (displaySelection is null) { ct.WaitHandle.WaitOne(250); continue; }
                        }
                        if (inServiceSecure && displays?.Switch.Unavailable != true && (displays is null || displays.Switch.Configured))
                        {
                            int preBitrate = bitrateTarget?.Invoke(activeVideo.Bitrate).Bitrate ?? activeVideo.Bitrate;
                            int preFps = Math.Min(QuicBitrateController.FramesPerSecond(activeVideo.FramesPerSecond, preBitrate), 60);
                            if (frameWait.WaitForCancellation(pacer.Delay(preFps))) break;
                            pacer.Started();
                            pacedServiceSecure = true;
                        }
                        long requestStart = Stopwatch.GetTimestamp();
                        watchdog?.Enter("service-capture");
                        // On the ordinary desktop leave the request latched until the
                        // preceding datagram write has completed. Secure capture needs
                        // the request before it can decide to skip unchanged pixels.
                        if ((inServiceSecure || barrier?.Pending(sequence) != true) && requestedKeyFrame())
                            forceNextKeyFrame = true;
                        bool separateSecurePointer = pointerSync && serviceDesktop.SupportsSeparatePointer;
                        bool allowUnchangedSecure = inServiceSecure && !forceNextKeyFrame && video?.Pending is null;
                        serviceFrame = serviceDesktop.Capture(displaySelection!.Device, ct, separateSecurePointer, allowUnchangedSecure).GetAwaiter().GetResult();
                        serviceCaptureMs = Stopwatch.GetElapsedTime(requestStart).TotalMilliseconds;
                        if (serviceFrame.Kind != ServiceDesktopKind.Default || serviceFrame.Epoch != desktopEpoch) CancelExtra();
                        if (serviceFrame.Epoch != desktopEpoch)
                        {
                            inServiceSecure = false;
                            // Reuse the negotiated display-generation barrier: old input is
                            // rejected until the Viewer actually presents the new desktop.
                            DisposeCaptureAndEncoder(ref encoder, ref capture);
                            forceNextKeyFrame = true;
                            codec = preferredCodec;
                            pointerEpoch++;
                            displays!.Invalidate(releaseInput);
                            var renewed = displays.TryRefresh(displays.Switch.Snapshot.Displays);
                            if (renewed is null) { ct.WaitHandle.WaitOne(250); continue; }
                            displaySelection = displays.Active;
                            desktopEpoch = serviceFrame.Epoch;
                            publisher.Publish(renewed, true, desktopEpoch);
                            if (serviceFrame.Kind != ServiceDesktopKind.Secure)
                                ResetPointer();
                            HostSessionLog.Write($"service_desktop_transition epoch={desktopEpoch} display_generation={renewed.Generation} kind={serviceFrame.Kind}");
                            continue;
                        }
                        if (displays!.Switch.Ready) serviceDesktop.TryConfirmDisplayed(desktopEpoch);
                        if (serviceFrame.Kind == ServiceDesktopKind.Transition) { inServiceSecure = false; ct.WaitHandle.WaitOne(25); continue; }
                        if (serviceFrame.Kind == ServiceDesktopKind.Unchanged) { inServiceSecure = true; continue; }
                    }
                    bool serviceSecure = serviceFrame?.Kind == ServiceDesktopKind.Secure;
                    inServiceSecure = serviceSecure;
                    if (backend == "test-idle" && sequence >= 1) { ct.WaitHandle.WaitOne(); break; }
                    if (displays?.TopologyEnabled == true && !serviceSecure &&
                        (displays.NeedsRefresh || clock.ElapsedMilliseconds >= nextTopologyProbe))
                    {
                        nextTopologyProbe = clock.ElapsedMilliseconds + 250;
                        stage = "display-topology-probe";
                        watchdog?.Enter("topology-enumerate");
                        var observed = displays.CurrentTopology();
                        watchdog?.Enter("topology-observe");
                        displays.Observe(observed, releaseInput);
                        if (displays.NeedsRefresh)
                        {
                            CancelExtra();
                            stage = "display-topology";
                            watchdog?.Enter(stage);
                            DisposeCaptureAndEncoder(ref encoder, ref capture);
                            pointerEpoch++;
                            var refreshed = displays.TryRefresh(observed);
                            if (refreshed is null) { ct.WaitHandle.WaitOne(250); continue; }
                            displaySelection = displays.Active;
                            forceNextKeyFrame = true;
                            publisher.Publish(refreshed, true, desktopEpoch);
                            if (refreshed.Unavailable) ResetPointer();
                            HostSessionLog.Write($"display_topology generation={refreshed.Generation} unavailable={refreshed.Unavailable} allowed={refreshed.Allowed.Length}");
                        }
                    }
                    if (displays?.Switch.Pending is { } requestedDisplay)
                    {
                        CancelExtra();
                        stage = "display-switch";
                        watchdog?.Enter(stage);
                        DisposeCaptureAndEncoder(ref encoder, ref capture);
                        pointerEpoch++;
                        var changed = displays.Commit(requestedDisplay);
                        if (changed is null) continue;
                        displaySelection = displays.Active;
                        forceNextKeyFrame = true;
                        publisher.Publish(changed, false, desktopEpoch);
                        ResetPointer();
                        HostSessionLog.Write($"display_switch generation={changed.Generation} selected={changed.Selected}");
                        if (serviceDesktop is not null)
                        {
                            if (serviceFrame?.Pixels is { Length: > 0 } oldPixels) System.Security.Cryptography.CryptographicOperations.ZeroMemory(oldPixels);
                            watchdog?.Enter("service-capture");
                            serviceFrame = serviceDesktop.Capture(displaySelection!.Device, ct, pointerSync && serviceDesktop.SupportsSeparatePointer, allowUnchanged: false).GetAwaiter().GetResult();
                            serviceSecure = serviceFrame.Kind == ServiceDesktopKind.Secure;
                        }
                    }
                    watchdog?.Enter("display-state");
                    if (displays?.Switch.Unavailable == true) { ResetPointer(); ct.WaitHandle.WaitOne(250); continue; }
                    if (displays is not null && !displays.Switch.Configured) { ct.WaitHandle.WaitOne(50); continue; }

                    // This producer is the sole display committer. Bind the cursor and
                    // encoded frame to the same generation before entering capture.
                    watchdog?.Enter("display-generation");
                    long frameGeneration = displays?.Switch.Generation ?? 0;
                    watchdog?.Enter("video-settings");
                    if (video?.Pending is { } desired && desired != activeVideo)
                    {
                        stage = "video-settings-apply";
                        videoSettingsApplyStarted = Stopwatch.GetTimestamp();
                        videoSettingsEncoderInitMs = 0;
                        bool rebuildEncoder = encoder is not null &&
                            (desired.Refresh != activeVideo.Refresh || desired.FramesPerSecond != activeVideo.FramesPerSecond ||
                             VideoSettingsProtocol.EncodedSize(encoderSourceWidth, encoderSourceHeight, desired.MaximumHeight) !=
                             VideoSettingsProtocol.EncodedSize(encoderSourceWidth, encoderSourceHeight, activeVideo.MaximumHeight));
                        H264Encoder? next = null;
                        bool waiting = false;
                        if (rebuildEncoder && (codec == MediaCodec.Av1 || !PreferQsv(desired)) &&
                            encoder is { Hardware: true, HevcHdr: false } && capture is DxgiCaptureBackend source &&
                            !serviceSecure && !forceSoftware && !qualitySwitchPending && highChroma is null &&
                            MediaProtocol.IsStandardVideo(codec) &&
                            (codec != MediaCodec.Hevc || disableHevc?.Invoke() != true) &&
                            (codec != MediaCodec.Av1 || disableAv1?.Invoke() != true))
                        {
                            var key = (desired, source, codec, encoderSourceWidth, encoderSourceHeight);
                            try
                            {
                                if (preparing is null || warmKey != key)
                                {
                                    preparing?.Dispose();
                                    preparing = null;
                                    warmKey = key;
                                    warmStarted = Stopwatch.GetTimestamp();
                                    warmSequence = sequence;
                                    warmBitrate = bitrateTarget?.Invoke(desired.Bitrate).Bitrate ?? desired.Bitrate;
                                    var size = VideoSettingsProtocol.EncodedSize(encoderSourceWidth, encoderSourceHeight, desired.MaximumHeight);
                                    int effectivePrepareGop = EffectiveGop(desired);
                                    preparing = new(source, size.Item1, size.Item2, desired.FramesPerSecond, warmBitrate,
                                        effectivePrepareGop, activeRateControl, activeRateControl == VideoRateControlPreference.ConstantQuality ? qualityQp : 0,
                                        codec == MediaCodec.Hevc, codec == MediaCodec.Av1,
                                        BufferOption(false, desired.Bitrate));
                                }
                                next = preparing.TryTake(source);
                                waiting = next is null;
                                if (!waiting)
                                {
                                    videoSettingsApplyStarted = warmStarted;
                                    videoSettingsEncoderInitMs = Stopwatch.GetElapsedTime(warmStarted).TotalMilliseconds;
                                    HostSessionLog.Write($"encoder_prepare result=ready generation={desired.Generation} old_frames={sequence - warmSequence} elapsed_ms={videoSettingsEncoderInitMs:F1}");
                                }
                            }
                            catch (Exception error) when (error is ExternalException or EntryPointNotFoundException)
                            {
                                // A device with only one simultaneous hardware session can
                                // still switch by releasing the old encoder before creation.
                                HostSessionLog.Write($"encoder_prepare result=fallback hresult=0x{error.HResult:X8}");
                            }
                        }
                        if (!waiting)
                        {
                            preparing?.Dispose();
                            preparing = null;
                            bitrateOnlySettingsChange = encoder is not null && !rebuildEncoder && desired.Bitrate != activeVideo.Bitrate;
                            if (rebuildEncoder)
                            {
                                encoder?.Dispose();
                                encoder = next;
                                softwareEncodeRate.Reset();
                                if (next is not null)
                                {
                                    configuredBitrate = warmBitrate;
                                    ReportEncoderRateControl(measureEncodedBitrate, next, warmBitrate, "prepared");
                                    rejectedBitrate = 0;
                                    awaitBitrateKeyFrame = false;
                                }
                            }
                            activeVideo = desired;
                            forceNextKeyFrame = true;
                            videoKeyAttempts = 0;
                        }
                        else videoSettingsApplyStarted = 0; // continue publishing the acknowledged generation
                    }
                    else if (preparing is not null)
                    {
                        preparing.Dispose();
                        preparing = null;
                    }
                    var (desiredBitrate, queueOnly) = bitrateTarget?.Invoke(activeVideo.Bitrate) ?? (activeVideo.Bitrate, false);
                    int effectiveFps = activeVideo.FramesPerSecond;
                    // 4:4:4 CRF and RGB lossless do not encode to the H.264 bitrate target.
                    if (MediaProtocol.IsStandardVideo(codec) && ((highChroma is null && hevc444 is null) || serviceSecure))
                        effectiveFps = QuicBitrateController.FramesPerSecond(effectiveFps, desiredBitrate);
                    if (encoder is not null && rejectedBitrate == desiredBitrate)
                        effectiveFps = BitrateRebuildPolicy.Pace(effectiveFps, configuredBitrate, desiredBitrate, queueOnly);
                    bool bitratePacingLimited = effectiveFps < activeVideo.FramesPerSecond;
                    bool softwarePacingLimited = encoder is { Hardware: false } && !serviceSecure && softwareEncodeRate.Limit < effectiveFps;
                    if (softwarePacingLimited) effectiveFps = softwareEncodeRate.Limit;
                    if (serviceSecure) effectiveFps = Math.Min(effectiveFps, 60);
                    if (!pacedServiceSecure)
                    {
                        watchdog?.Enter("frame-pacing");
                        var delay = pacer.Delay(effectiveFps);
                        if (delay > TimeSpan.Zero && frameWait.WaitForCancellation(delay)) break;
                    }
                    // Avoid aging dependent predictions behind a stalled write. Never
                    // consume a refresh request here or keep a captured image waiting.
                    // An ordinary key request stays latched until this write finishes.
                    // A path handoff must be able to prepare its own independent frame.
                    if (barrier?.Pending(sequence) == true && !serviceSecure && !forceNextKeyFrame &&
                        video?.Pending is null && VideoWriteBarrier.SamePath(keyAttempt,
                            options.RecoveryAttempt?.Invoke() ?? 0, options.ReliableVideo(), options.PathChanging?.Invoke() == true))
                    {
                        CancelExtra();
                        watchdog?.Enter("queue-space");
                        long waitStart = Stopwatch.GetTimestamp();
                        barrier.WaitForProgress(sequence);
                        long waited = Stopwatch.GetTimestamp() - waitStart;
                        long capacity = Stopwatch.Frequency * QuicSendStatistics.HostVideoQueueCapacity / effectiveFps;
                        reportQueueWait?.Invoke(waited, barrier.QueueWait(waited, capacity));
                        if (labChart is not null) writeWaitTicks += waited;
                        continue;
                    }
                    if (barrier is not null)
                    {
                        barrier.OnNextCapture(sequence);
                        if (labChart is not null && writeWaitTicks != 0)
                            Console.WriteLine($"lab_blur gate {sequence} {(long)Stopwatch.GetElapsedTime(0, writeWaitTicks).TotalMicroseconds}");
                        writeWaitTicks = 0;
                        barrier = null;
                    }
                    // RGB and 4:4:4 can skip unsent captures. Keep at most one pending
                    // frame behind the sender to limit capture and encode work on a slow link.
                    int queueLimit = !options.ReliableVideo() && highChroma is null && hevc444 is null && MediaProtocol.IsStandardVideo(codec)
                        ? QuicSendStatistics.HostVideoQueueCapacity : 1;
                    if (!serviceSecure && options.ReliableVideo() && options.WaitForViewer())
                    {
                        CancelExtra();
                        long started = Stopwatch.GetTimestamp();
                        if (ct.WaitHandle.WaitOne(8)) break;
                        long waited = Stopwatch.GetTimestamp() - started;
                        reportQueueWait?.Invoke(waited, waited);
                        continue;
                    }
                    if (refinementKey != 0 && (queue.Depth > 0 || desiredBitrate != configuredBitrate || queueOnly))
                        CancelExtra();
                    if (!serviceSecure && queue.Depth >= queueLimit)
                    {
                        // Capture has not started, so the full queue does not increment the drop count.
                        long waitStarted = Stopwatch.GetTimestamp();
                        watchdog?.Enter("queue-space");
                        queue.WaitForSpace(queueLimit, 16);
                        long waited = Stopwatch.GetTimestamp() - waitStarted;
                        reportQueueWait?.Invoke(waited, waited);
                        if (ct.IsCancellationRequested) break;
                        continue;
                    }
                    if ((highChroma is not null || hevc444 is not null) && !serviceSecure && !forceNextKeyFrame && video?.Pending is null &&
                        chromaPacer?.Delay() is { Ticks: > 0 } chromaDelay)
                    {
                        if (frameWait.WaitForCancellation(chromaDelay)) break;
                        continue;
                    }

                    stage = "capture-init";
                    if (backend == "test-topology-init-race" && sequence >= 4 && !injectedTopologyRace && displays?.Switch.Ready == true)
                    {
                        injectedTopologyRace = true;
                        throw new ExternalException("Injected output disappeared during initialization", unchecked((int)0x887A0002));
                    }
                    watchdog?.Enter("capture-init");
                    capture ??= synthetic || serviceSecure ? null : CreateCapture(backend, displaySelection);
                    watchdog?.Enter("frame-rate-hint");
                    bool hdrCandidate = capture is DxgiCaptureBackend hdrSource &&
                        hdrSource.RetainHdr(!hdrFailed && tryHevc && !forceSoftware && !serviceSecure &&
                            disableHevc?.Invoke() != true && options.AllowHdr?.Invoke() == true);
                    if (capture is DxgiCaptureBackend captureWithRate) captureWithRate.SetFrameRateHint(activeVideo.FramesPerSecond);
                    stage = "capture-frame";
                    watchdog?.Enter(stage);
                    if ((backend == "test-capture-recovery" && sequence >= 4 && !injectedCaptureLoss) || (backend == "test-capture-exhausted" && sequence >= 4))
                    {
                        injectedCaptureLoss = true;
                        throw new ExternalException($"Injected capture access loss attempt {recovery.Attempts + 1}", unchecked((int)0x887A0026));
                    }
                    long captureStarted = Stopwatch.GetTimestamp();
                    int testWidth = backend == "test-resolution" && sequence >= 30 ? 1920 : 1280;
                    int testHeight = backend == "test-resolution" && sequence >= 30 ? 1080 : 720;
                    bool oversizedTest = backend == "test-oversized-udp" && sequence == 0;
                    if (displays is not null && synthetic) { var bounds = displays.Bounds; testWidth = bounds.Width; testHeight = bounds.Height; }
                    if (oversizedTest) { testWidth = 2560; testHeight = 1440; }

                    watchdog?.Enter("refresh-check");
                    bool forceRequested = requestedKeyFrame();
                    // A rejection can arrive between sampling AllowHdr and consuming its
                    // keyframe request. Refresh the cached SDR image even on an idle desktop.
                    forceNextKeyFrame |= forceRequested || (encoder?.HevcHdr == true && !hdrCandidate);
                    long currentDrops = queue.Dropped;
                    if (recoveryGuard && sequence > 0 && (forceRequested || currentDrops != previousDrops))
                        lastRecoveryMs = clock.ElapsedMilliseconds;
                    if (currentDrops != previousDrops && MediaProtocol.IsStandardVideo(codec)) queueKeyFramePending = true;
                    previousDrops = currentDrops;
                    bool forceForQueueDrop = queueKeyFramePending && clock.ElapsedMilliseconds >= nextQueueKeyFrame;
                    bool refresh = forceRequested || forceNextKeyFrame || forceForQueueDrop || video?.Pending is not null;
                    if (refinementKey != 0 && (refresh || queueKeyFramePending || awaitBitrateKeyFrame || encoder is null))
                        CancelExtra();
                    // Recheck session control promptly when the native capture is waiting on an idle desktop.
                    // Static refinement must not hold the producer for 100 ms during a path change.
                    int captureWaitMilliseconds = capture is not DxgiCaptureBackend ? 100
                        : pendingStaticSettleFrames > 0 ? Math.Clamp(1000 / effectiveFps, 8, 50)
                        : refresh || idlePolls < 8 ? 16 : idlePolls < 24 ? 32 : 50;
                    bool isStaticSettle = false;
                    bool isHybridRefine = false;
                    if (backend == "test-pointer-sync" && clock.ElapsedMilliseconds >= nextSyntheticPointerMs &&
                        syntheticPointerStep < SyntheticPointerStepCount && (sequence > 0 || syntheticPointerStep == 0))
                    {
                        syntheticPointerStep++;
                        nextSyntheticPointerMs = clock.ElapsedMilliseconds + 35;
                        var syntheticPointer = SyntheticPointerMetadata(syntheticPointerStep);
                        pointerUpdated?.Invoke(new(syntheticPointer, frameGeneration, pointerEpoch, "synthetic", syntheticPointerStep != 9));
                    }

                    watchdog?.Enter("capture-frame");
                    // N90 fixture: 24 distinct updates every two seconds. Repeats and
                    // recovery keys must not advance the source or change its pixels.
                    if (scripted && motionStart < 0) motionStart = clock.ElapsedMilliseconds;
                    bool paused = labChart is not null ? clock.ElapsedMilliseconds < stopUntil : staticProbe ? motionSamples >= 181 :
                        scripted && clock.ElapsedMilliseconds - motionStart < motionSamples / 24 * 2000L;
                    var frame = serviceSecure
                        ? new CapturedFrame(serviceFrame!.Width, serviceFrame.Height, serviceFrame.Pixels,
                            new(Stopwatch.GetTimestamp(), 1, [], [], serviceFrame.PointerX - displaySelection!.Bounds.X,
                                serviceFrame.PointerY - displaySelection.Bounds.Y, false,
                                pointerSync && serviceDesktop!.SupportsSeparatePointer ? 0u : CaptureMetadata.HostManagedPointer, 0, 0, 0, 0, 0, []))
                        : synthetic
                            ? paused || backend is ("test-video-settings-static" or "test-desktop-pause" or "test-pointer-sync") && sequence > 0
                                ? (refresh ? staticFrame : null)
                                : new CapturedFrame(testWidth, testHeight, labChart?.Frame(++motionSamples) ?? CodecVerification.Pattern(testWidth, testHeight,
                                    scripted ? motionSamples++ % 200 : (int)(sequence % 200)),
                                    backend == "test-pointer-sync" ? SyntheticPointerMetadata(1)
                                        : new(Stopwatch.GetTimestamp(), scripted ? (uint)motionSamples : 1u, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []))
                            : CaptureFrameRefresh.Read(capture!, refresh, captureWaitMilliseconds);
                    watchdog?.Enter("capture-metadata");
                    idlePolls = frame is null && !refresh ? Math.Min(24, idlePolls + 1) : 0;
                    if (scripted && !paused) staticFrame = frame;
                    if (chart && frame?.Bgra is { } chartPixels) VideoLabChart.Paint(chartPixels, (int)(sequence % 16));
                    // Even pointer-only or ambiguous acquisitions displace the experimental budget.
                    // Check again after the blocking capture, without consuming a pending refresh.
                    long extraKey = 0;
                    if (refinementKey != 0 && !BlurExperiment.CanReuse(frame is not null, Current(frameGeneration, pauseRevision),
                        queue.Depth, options.LastWritten?.Invoke(), sequence, pipelineLabKey && sequence == refinementKey))
                        CancelExtra();
                    if (frame is null && (!synthetic || scripted) && !serviceSecure && !refresh && pendingStaticSettleFrames > 0 &&
                        MediaProtocol.IsStandardVideo(codec) && encoder is not null &&
                        (scripted ? staticFrame : capture?.CachedFrame()) is { } settleFrame)
                    {
                        frame = settleFrame;
                        extraKey = BlurExperiment.Consume(ref refinementKey, ref pendingStaticSettleFrames);
                        isStaticSettle = true;
                    }
                    else if (frame is null && !synthetic && !serviceSecure && !refresh && hybridTextRefinement &&
                        !hybridRefined && pendingStaticSettleFrames == 0 && idlePolls >= 4 &&
                        MediaProtocol.IsStandardVideo(codec) && capture?.CachedFrame() is { } refineFrame)
                    {
                        frame = refineFrame;
                        isHybridRefine = true;
                        hybridRefined = true;
                    }
                    else if (frame is not null && !isStaticSettle)
                    {
                        hybridRefined = false;
                    }
                    if ((oversizedTest || qualityFallbackFixture == "oversized" && qualitySwitchPending ||
                        backend == "test-quality-budget" && activeRateControl == VideoRateControlPreference.ConstantQuality &&
                        desiredBitrate == VideoSettingsProtocol.MinimumBitrate) &&
                        frame?.Bgra is { } pixels)
                        new Random(1).NextBytes(pixels);
                    if (backend is ("test-video-settings-static" or "test-desktop-pause" or "test-pointer-sync") && frame is not null)
                        staticFrame = frame;
                    double captureMs = serviceSecure ? serviceCaptureMs : Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
                    watchdog?.Enter("capture-backend-kind");
                    var wgc = pointerSync && !serviceSecure &&
                        capture is DxgiCaptureBackend { UsesWindowsGraphicsCapture: true } hdr ? hdr : null;
                    if (wgc is not null)
                    {
                        watchdog?.Enter("wgc-pointer");
                        pointerUpdated?.Invoke(new(wgc.SampleWgcPointer(), frameGeneration, pointerEpoch, "wgc-win32"));
                    }
                    if (frame is null)
                    {
                        CancelExtra();
                        windows?.Idle(clock.ElapsedMilliseconds);
                        if (capture is DxgiCaptureBackend) dxgiCounters.IdlePolls++;
                        // The static synthetic source has no blocking capture call.
                        if (synthetic || capture is GdiCaptureBackend) ct.WaitHandle.WaitOne(10);
                        continue;
                    }
                    if (!isStaticSettle) reportProgress?.Invoke(++captureCount, sequence);
                    if (pointerSync && !synthetic && !isStaticSettle && wgc is null)
                    {
                        watchdog?.Enter("pointer-enqueue");
                        pointerUpdated!(new(frame.Metadata, frameGeneration, pointerEpoch,
                            capture is DxgiCaptureBackend ? "dxgi" : "gdi"));
                    }
                    watchdog?.Enter("classify-damage");
                    bool hasDesktopChange = scripted ? !paused : !synthetic && !serviceSecure && !isStaticSettle && capture is not null;
                    if (capture is DxgiCaptureBackend && !isStaticSettle)
                    {
                        var changeKind = dxgiCounters.RecordFrame(frame, watchdog);
                        hasDesktopChange = changeKind == CaptureChangeKind.DesktopChanged;
                        if (pointerSync && changeKind == CaptureChangeKind.PointerOnly && !refresh && sequence > 0 && pendingStaticSettleFrames == 0)
                        {
                            windows?.Idle(clock.ElapsedMilliseconds);
                            continue;
                        }
                    }
                    // An accepted frame has already spent part of its interval waiting for capture.
                    if (!pacedServiceSecure) pacer.StartedAt(captureStarted);
                    if (capture is DxgiCaptureBackend dxgi && !ReferenceEquals(colorSource, dxgi))
                    {
                        // A color-mode change recreates DXGI. Query only once per context.
                        watchdog?.Enter("capture-color");
                        HostSessionLog.Write("capture_color " + dxgi.ColorStatus);
                        colorSource = dxgi;
                    }

                    watchdog?.Enter("encoder-size");
                    long timestamp = commonClock
                        ? (long)(Stopwatch.GetTimestamp() * (10_000_000d / Stopwatch.Frequency))
                        : (long)(clock.Elapsed.TotalSeconds * 10_000_000);
                    bool force = forceRequested || forceForQueueDrop || sequence == 0 || forceNextKeyFrame || awaitBitrateKeyFrame;
                    long encodeStarted = Stopwatch.GetTimestamp();
                    var (encodedWidth, encodedHeight) = VideoSettingsProtocol.EncodedSize(frame.Width, frame.Height, activeVideo.MaximumHeight);
                    bool scaled = encodedWidth != frame.Width || encodedHeight != frame.Height;
                    if (encoder is not null && (encoderSourceWidth != frame.Width || encoderSourceHeight != frame.Height))
                    {
                        encoder.Dispose(); encoder = null;
                        softwareEncodeRate.Reset();
                        force = true;
                    }
                    if (encoder?.HevcHdr == true && !hdrCandidate)
                    {
                        encoder.Dispose(); encoder = null;
                        force = true;
                        HostSessionLog.Write("hdr_disabled fallback=sdr");
                    }
                    if (codec == MediaCodec.Av1 && (serviceSecure || disableAv1?.Invoke() == true))
                    {
                        tryAv1 = false;
                        HostSessionLog.Write($"av1_disabled fallback={(tryHevc && !serviceSecure ? "hevc" : "h264")}");
                        encoder?.Dispose(); encoder = null;
                        codec = MediaCodec.H264;
                        force = true;
                    }
                    if (codec == MediaCodec.Hevc && (serviceSecure || disableHevc?.Invoke() == true))
                    {
                        tryHevc = false;
                        HostSessionLog.Write("hevc_disabled fallback=h264");
                        encoder?.Dispose(); encoder = null;
                        codec = MediaCodec.H264;
                        force = true;
                    }
                    if (serviceSecure && codec == MediaCodec.H264444) codec = MediaCodec.H264;
                    if (watchdog?.TakeStaleMetadata() == true)
                    {
                        // A late frame must not become the first frame of a new path.
                        forceNextKeyFrame = true;
                        pendingStaticSettleFrames = 0;
                        pointerEpoch++;
                        CancelExtra();
                        HostSessionLog.Write($"producer_skip_stale_metadata sequence={sequence}");
                        continue;
                    }

                    stage = "encoder-init";
                    watchdog?.Enter(stage);
                    if (encoder is null && MediaProtocol.IsStandardVideo(codec) && ((highChroma is null && hevc444 is null) || serviceSecure))
                    {
                        softwareEncodeRate.Reset();
                        long encoderInitStarted = Stopwatch.GetTimestamp();
                        int effectiveGop = EffectiveGop(activeVideo);
                        bool attemptedHdr = hdrCandidate;
                        encoder = CreateStandardEncoder(capture, backend, capabilities, encodedWidth, encodedHeight,
                            activeVideo.FramesPerSecond, desiredBitrate, effectiveGop, PreferQsv(activeVideo), activeRateControl, qualityQp,
                            encoderPreference, codecPriority, policyRequiresSoftware, forceSoftware, synthetic, serviceSecure,
                            simulateQualityFallbackFailure, qualitySwitchPending, requireBitrateTarget, disableHevc, disableAv1,
                            BufferOption(serviceSecure, activeVideo.Bitrate), ref hdrCandidate, ref tryHevc, ref tryAv1, ref codec, ref encoderFallback);
                        if (attemptedHdr && !hdrCandidate) hdrFailed = true;
                        encoderSourceWidth = frame.Width;
                        encoderSourceHeight = frame.Height;
                        if (videoSettingsApplyStarted != 0)
                            videoSettingsEncoderInitMs += Stopwatch.GetElapsedTime(encoderInitStarted).TotalMilliseconds;
                        configuredBitrate = desiredBitrate;
                        rejectedBitrate = 0;
                        awaitBitrateKeyFrame = false;
                        ReportEncoderRateControl(measureEncodedBitrate, encoder, configuredBitrate, "create");
                        Console.WriteLine($"backend={capture?.Name ?? "synthetic-test"} codec={codec} hardware_encode={encoder?.Hardware == true} encoder={encoder?.Name ?? "Deflate"} requested_encoder={encoderPreference}");
                    }
                    if (encoder is not null && desiredBitrate != configuredBitrate && desiredBitrate != rejectedBitrate)
                    {
                        bitrateStatus = encoder.SetBitrateStatus(desiredBitrate);
                        bool applied = bitrateStatus == 0;
                        if (applied) { configuredBitrate = desiredBitrate; rejectedBitrate = 0; bitrateOnlySettingsChange = false; }
                        else rejectedBitrate = desiredBitrate;
                        HostSessionLog.Write($"adaptive_bitrate target={desiredBitrate} ceiling={activeVideo.Bitrate} applied={applied} method=in-place hresult=0x{bitrateStatus:X8}");
                        ReportEncoderRateControl(measureEncodedBitrate, encoder, configuredBitrate, applied ? "bitrate" : "rejected");
                        if (labChart is not null && encoder.UsesQsv)
                            Console.WriteLine($"lab_blur qsv_rate encoder={encoder.Name} instance={encoder.Instance} target={desiredBitrate} applied={applied}");
                    }

                    RetiringBitrateEncoder? retiredEncoder = null;
                    bool rebuildAllowed = rebuildPolicy.ShouldRebuild(configuredBitrate, desiredBitrate,
                        activeVideo.Bitrate, bitrateOnlySettingsChange, clock.ElapsedMilliseconds,
                        lastBitrateRebuild == 0 ? long.MaxValue : (long)Stopwatch.GetElapsedTime(lastBitrateRebuild).TotalMilliseconds, queueOnly);
                    if (encoder is not null && rejectedBitrate == desiredBitrate && rebuildAllowed)
                    {
                        HostSessionLog.Write($"adaptive_bitrate stage=rebuild_begin sequence={sequence} current={configuredBitrate} target={desiredBitrate} queue_only={queueOnly}");
                        lastBitrateRebuild = Stopwatch.GetTimestamp();
                        bool explicitBitrateChange = bitrateOnlySettingsChange;
                        bitrateOnlySettingsChange = false;
                        try
                        {
                            H264Encoder replacement;
                            double encoderInitMs;
                            long encoderInitStarted = Stopwatch.GetTimestamp();
                            try
                            {
                                int effectiveRebuildGop = EffectiveGop(activeVideo);
                                replacement = new(capture as DxgiCaptureBackend, encodedWidth, encodedHeight,
                                    encoder.Hardware, activeVideo.FramesPerSecond, desiredBitrate, effectiveRebuildGop, activeRateControl,
                                    activeRateControl == VideoRateControlPreference.ConstantQuality ? qualityQp : 0, hevc: codec == MediaCodec.Hevc, av1: codec == MediaCodec.Av1, hdr: encoder.HevcHdr,
                                    diagnosticBufferMs: BufferOption(serviceSecure, activeVideo.Bitrate), qsvIntraRefresh: encoder.UsesQsv);
                            }
                            finally
                            {
                                encoderInitMs = Stopwatch.GetElapsedTime(encoderInitStarted).TotalMilliseconds;
                                if (videoSettingsApplyStarted != 0) videoSettingsEncoderInitMs += encoderInitMs;
                            }
                            retiredEncoder = new(encoder, desiredBitrate, activeVideo.Bitrate, bitrateStatus, encoderInitMs);
                            encoder = replacement;
                            configuredBitrate = desiredBitrate;
                            rejectedBitrate = 0;
                            awaitBitrateKeyFrame = true;
                            force = true;
                        }
                        catch (Exception error) when (error is ExternalException or DllNotFoundException or BadImageFormatException)
                        {
                            HostSessionLog.Write($"adaptive_bitrate target={desiredBitrate} ceiling={activeVideo.Bitrate} applied=False method=recreate hresult=0x{error.HResult:X8}");
                            if (explicitBitrateChange)
                            {
                                encoder?.Dispose(); encoder = null;
                                continue;
                            }
                        }
                    }

                    // Let the sender take the replacement's keyframe before the old MFT shuts down.
                    // The capture thread still releases it on every exit from this iteration.
                    using var retireAfterFrame = retiredEncoder;
                    if (retireAfterFrame.HasValue)
                    {
                        HostSessionLog.Write($"adaptive_bitrate stage=encoder_ready sequence={sequence} target={desiredBitrate}");
                        ReportEncoderRateControl(measureEncodedBitrate, encoder, configuredBitrate, "rebuild");
                    }

                    EncodedVideo? encoded;
                    bool candidate = false;
                    bool uniqueTime = timestamp > lastInputTime;
                    lastInputTime = Math.Max(lastInputTime, timestamp);
                    if (extraKey != 0 && (force || !Current(frameGeneration, pauseRevision)))
                    {
                        CancelExtra();
                        if (!force) continue;
                        extraKey = 0; // Existing recovery owns this submission.
                    }
                    bool tiledRgb = false;
                    byte[]? deltaSource = null;
                    stage = "encode-submit";
                    watchdog?.Enter(stage);
                    long encodeSubmitStarted = Stopwatch.GetTimestamp();
                    if ((backend == "test-software-resolution-pressure" || backend == "test-software-pressure" && sequence < 24) &&
                        ct.WaitHandle.WaitOne(60)) break;
                    if (video?.Pending == activeVideo && ++videoKeyAttempts > 60)
                        throw new InvalidDataException("Video settings keyframe boundary unavailable");
                    if (backend == "test-producer-failure" && sequence >= 4)
                        throw new InvalidDataException("Injected producer failure after four frames");
                    if (encoder?.Hardware == true &&
                        (backend == "test-runtime-fallback" && sequence >= 4 ||
                         backend == "test-pending-encoder-fallback" && video?.Pending == activeVideo))
                        throw new ExternalException("Injected hardware encoder runtime failure", unchecked((int)0x80004005));

                    if (hevc444 is not null && !serviceSecure)
                    {
                        byte[] chromaPixels = CaptureFrameRefresh.ReadPixels(capture!, frame, ref readbackBuffer);
                        try
                        {
                            var accessUnit = hevc444Encoder!.EncodeAccessUnit(chromaPixels, frame.Width, frame.Height, force, ct);
                            encoded = new(accessUnit.Data, accessUnit.KeyFrame, timestamp);
                            codec = MediaCodec.Hevc444;
                        }
                        catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
                        {
                            HostSessionLog.Write($"hevc_444_fallback type={error.GetType().Name}");
                            hevc444Encoder!.Dispose();
                            hevc444 = null;
                            encoderFallback = EncoderFallbackReason.HighChromaFailed;
                            unreportedRuntimeFallback = encoderFallback;
                            codec = MediaCodec.H264;
                            forceNextKeyFrame = true;
                            continue;
                        }
                    }
                    else if (highChroma is not null && !serviceSecure)
                    {
                        byte[] chromaPixels = CaptureFrameRefresh.ReadPixels(capture!, frame, ref readbackBuffer);
                        if (backend == "test-h264-444-runtime-fallback" && sequence == 15)
                            highChromaEncoder!.TerminateWorkerForVerification();
                        try
                        {
                            var accessUnit = highChromaEncoder!.EncodeAccessUnit(chromaPixels, frame.Width, frame.Height, force, ct);
                            encoded = new(accessUnit.Data, accessUnit.KeyFrame, timestamp);
                            codec = MediaCodec.H264444;
                            if (forceRequested && highChromaEncoder.GopFrames > 1)
                                HostSessionLog.Write(FormattableString.Invariant(
                                    $"h264_444_refresh sequence={sequence + 1} warm_worker={highChromaEncoder.UsedWarmWorker} payload_bytes={accessUnit.Data.Length} encode_ms={Stopwatch.GetElapsedTime(encodeSubmitStarted).TotalMilliseconds:F2}"));
                        }
                        catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
                        {
                            HostSessionLog.Write($"h264_444_fallback type={error.GetType().Name}");
                            highChromaEncoder!.Dispose();
                            highChroma = null;
                            encoderFallback = EncoderFallbackReason.HighChromaFailed;
                            unreportedRuntimeFallback = encoderFallback;
                            codec = MediaCodec.H264;
                            forceNextKeyFrame = true;
                            continue;
                        }
                    }
                    else if (isHybridRefine && losslessTiles && !serviceSecure)
                    {
                        byte[] refinePixels = CaptureFrameRefresh.ReadPixels(capture!, frame, ref readbackBuffer);
                        if (scaled) refinePixels = BgraDownsampling.Resize(refinePixels, frame.Width, frame.Height, encodedWidth, encodedHeight);
                        byte[]? tiles = LosslessRgbTiles.TryEncode(refinePixels, encodedWidth, encodedHeight);
                        var compressed = DeflateBgra.Encode(refinePixels, tiles);
                        tiledRgb = compressed.Tiled;
                        encoded = new(compressed.Data, true, timestamp);
                        needKeyFrameAfterRefine = true;
                    }
                    else if (!serviceSecure && encoder is { Hardware: true } && capture is DxgiCaptureBackend)
                    {
                        if (needKeyFrameAfterRefine) { force = true; needKeyFrameAfterRefine = false; }
                        candidate = measureEncodedBitrate && uniqueTime && !queueKeyFramePending &&
                            BlurExperiment.Candidate(codec, hasDesktopChange, force, refresh, isStaticSettle,
                                isHybridRefine, serviceSecure, hybridTextRefinement);
                        encoded = encoder.EncodeGpu(timestamp, force);
                        if (encoder.HevcHdr && encoded is { KeyFrame: true })
                        {
                            if (!HevcHdrFormat.TryPreparePqKeyFrame(encoded.Data, out var hdrData))
                                throw new ExternalException("HEVC SPS does not confirm Main10 4:2:0 BT.2020 PQ");
                            HostSessionLog.Write($"hdr_keyframe format=hevc-main10-pq color_description_added={!ReferenceEquals(hdrData, encoded.Data)}");
                            if (!ReferenceEquals(hdrData, encoded.Data)) encoded = encoded with { Data = hdrData };
                        }
                    }
                    else
                    {
                        byte[] encodePixels = !losslessDelta
                            ? CaptureFrameRefresh.ReadPixels(capture!, frame, ref readbackBuffer)
                            : frame.Bgra ?? capture!.ReadPixels(frame);
                        if (scaled) encodePixels = BgraDownsampling.Resize(encodePixels, frame.Width, frame.Height, encodedWidth, encodedHeight);
                        if (encoder is not null)
                        {
                            if (needKeyFrameAfterRefine) { force = true; needKeyFrameAfterRefine = false; }
                            candidate = measureEncodedBitrate && uniqueTime && !queueKeyFramePending &&
                                BlurExperiment.Candidate(codec, hasDesktopChange, force, refresh, isStaticSettle,
                                    isHybridRefine, serviceSecure, hybridTextRefinement);
                            encoded = encoder.EncodeBgra(encodePixels, timestamp, force);
                        }
                        else if (losslessDelta && !serviceSecure)
                        {
                            // Only the sender knows the reference that made it onto the wire.
                            deltaSource = encodePixels; // Capture and resize publish immutable managed pixel arrays.
                            encoded = new([], true, timestamp);
                        }
                        else
                        {
                            byte[]? tiles = losslessTiles && !serviceSecure
                                ? LosslessRgbTiles.TryEncode(encodePixels, encodedWidth, encodedHeight) : null;
                            var compressed = DeflateBgra.Encode(encodePixels, tiles);
                            tiledRgb = compressed.Tiled;
                            encoded = new(compressed.Data, true, timestamp);
                        }
                    }

                    long submittedAt = Stopwatch.GetTimestamp();
                    var submitTime = Stopwatch.GetElapsedTime(encodeSubmitStarted, submittedAt);
                    bool matched = uniqueTime && encoded?.Timestamp == timestamp;
                    if (windows is not null && encoder is not null && !isHybridRefine)
                    {
                        windows.Begin(encoder.Instance, frameGeneration, activeVideo.Generation, configuredBitrate);
                        if (encoded is not null)
                        {
                            windows.Observe(new(encoded.Timestamp, encoded.Data.Length, encoded.OutputQp,
                                (long)submitTime.TotalMicroseconds, encoded.KeyFrame),
                                matched ? force : null, clock.ElapsedMilliseconds);
                            if (firstOutputInstance != encoder.Instance)
                            {
                                firstOutputInstance = encoder.Instance;
                                ReportEncoderRateControl(true, encoder, configuredBitrate, "first_output", labChart is not null);
                            }
                        }
                        else windows.Idle(clock.ElapsedMilliseconds);
                    }
                    if (extraKey != 0)
                        HostSessionLog.WriteSample($"encoder_refinement key={extraKey} submitted=1 timestamp={timestamp} matched={matched} output_timestamp={encoded?.Timestamp.ToString() ?? "unknown"} output_bytes={(matched ? encoded!.Data.Length.ToString() : "unknown")}");
                    if (forceForQueueDrop) nextQueueKeyFrame = clock.ElapsedMilliseconds + 500;
                    if (encoder is { Hardware: false } && !serviceSecure &&
                        softwareEncodeRate.Observe(submitTime.TotalMilliseconds))
                        HostSessionLog.WriteSample($"software_encode_pacing fps_limit={softwareEncodeRate.Limit}");
                    watchdog?.Enter("encode-finish");
                    if (retireAfterFrame.HasValue)
                        HostSessionLog.Write($"adaptive_bitrate stage=first_submit_returned sequence={sequence} produced={encoded is not null}");
                    if (encoded is null) continue;

                    if (qualityBudget is not null && MediaProtocol.IsStandardVideo(codec) && encoder is not null &&
                        activeRateControl == VideoRateControlPreference.ConstantQuality)
                    {
                        if (!ReferenceEquals(budgetEncoder, encoder))
                        {
                            budgetEncoder = encoder;
                            enforceQualityBudget = encoder.ReadRateControl()?.Mode != 0;
                        }
                        if (enforceQualityBudget && !qualityBudget.TryAdmit(encoded.Data.Length, desiredBitrate))
                        {
                            HostSessionLog.Write($"quality_budget_exceeded target={desiredBitrate} rejected_bytes={encoded.Data.Length}");
                            qualityBudgetExceeded = qualitySwitchPending = forceNextKeyFrame = true;
                            unreportedRuntimeFallback = EncoderFallbackReason.QualityBudgetExceeded;
                            activeRateControl = VideoRateControlPreference.ConstantBitrate;
                            encoder.Dispose(); encoder = null;
                            budgetEncoder = null;
                            continue;
                        }
                    }
                    if (qualitySwitchPending)
                    {
                        if (!encoded.KeyFrame)
                        {
                            if (++qualitySwitchAttempts > 60) throw new InvalidDataException("Quality fallback keyframe unavailable");
                            forceNextKeyFrame = true;
                            continue;
                        }
                        qualitySwitchPending = false;
                    }
                    if (encoded.KeyFrame) queueKeyFramePending = false;
                    if (awaitBitrateKeyFrame)
                    {
                        if (!encoded.KeyFrame) { forceNextKeyFrame = true; continue; }
                        awaitBitrateKeyFrame = false;
                    }
                    if (measureEncodedBitrate && encoder is not null)
                        bitrateWindow.Observe(configuredBitrate, encoded.Data.Length, encoded.KeyFrame, forceRequested, forceForQueueDrop, isStaticSettle);

                    double encodeMs = Stopwatch.GetElapsedTime(encodeStarted, submittedAt).TotalMilliseconds; // Exclude settings ACK IO/diagnostics from source encode timing.
                    if (video is not null && unreportedRuntimeFallback != EncoderFallbackReason.None)
                    {
                        if (!encoded.KeyFrame) { forceNextKeyFrame = true; continue; }
                        var state = video.CommitFallback(activeVideo, unreportedRuntimeFallback);
                        activeVideo = state.VideoSettings!;
                        bitrateOnlySettingsChange = false;
                        videoSettingsApplyStarted = 0;
                        unreportedRuntimeFallback = EncoderFallbackReason.None;
                        videoChanged!(state);
                        HostSessionLog.Write($"video_settings_fallback generation={activeVideo.Generation} request_sequence={state.Sequence} reason={(EncoderFallbackReason)state.Code}");
                    }
                    else if (video?.Pending == activeVideo)
                    {
                        if (!encoded.KeyFrame) { forceNextKeyFrame = true; continue; }
                        double applyMs = videoSettingsApplyStarted == 0 ? 0 :
                            Stopwatch.GetElapsedTime(videoSettingsApplyStarted).TotalMilliseconds;
                        var committed = video.Commit(activeVideo);
                        bitrateOnlySettingsChange = false;
                        videoChanged!(committed);
                        HostSessionLog.Write(FormattableString.Invariant(
                            $"video_settings generation={activeVideo.Generation} fps_limit={activeVideo.FramesPerSecond} target_bitrate={activeVideo.Bitrate} codec={codec} accepted_setting_mask={encoder?.Timing.AcceptedSettings ?? 0} apply_to_keyframe_ms={applyMs:F2} mft_init_ms={videoSettingsEncoderInitMs:F2} keyframe_attempts={videoKeyAttempts}"));
                        videoSettingsApplyStarted = 0;
                    }
                    forceNextKeyFrame &= !encoded.KeyFrame;
                    bool eligible = BlurExperiment.Eligible(candidate, encoded.KeyFrame, encoded.Timestamp, timestamp) &&
                        Current(frameGeneration, pauseRevision);
                    if (!isStaticSettle)
                    {
                        firstSettleBytes = 0;
                        if (encoded.KeyFrame)
                        {
                            pendingStaticSettleFrames = eligible && queue.Depth == 0 && !queueOnly &&
                                configuredBitrate == desiredBitrate && activeVideo.Bitrate == 20_000_000 ? experiment.ExtraFrames : 0;
                            refinementKey = pendingStaticSettleFrames > 0 ? sequence + 1 : 0;
                        }
                        else if (hasDesktopChange && MediaProtocol.IsStandardVideo(codec)) pendingStaticSettleFrames = 6;
                    }
                    else if (extraKey == 0 && limitRefinement && (scripted || capture is DxgiCaptureBackend) && !encoded.KeyFrame &&
                        encoded.Timestamp == timestamp && configuredBitrate == desiredBitrate)
                    {
                        if (pendingStaticSettleFrames == 5) firstSettleBytes = encoded.Data.Length;
                        if (pendingStaticSettleFrames == 4 &&
                            StaticRefinementBudget.CanStop(codec, encoder?.Hardware == true, encodedWidth, encodedHeight,
                                activeVideo.FramesPerSecond, configuredBitrate, firstSettleBytes, encoded.Data.Length,
                                clock.ElapsedMilliseconds - lastRecoveryMs))
                            pendingStaticSettleFrames = 0;
                    }

                    encodeMetrics.Add(synthetic ? "generate" : "acquire", captureMs);
                    if (encoder is not null)
                    {
                        var t = encoder.Timing;
                        uploaded += checked((long)t.UploadBytes);
                        accepted = t.AcceptedSettings;
                        encodeMetrics.Add("upload_submit", t.UploadSubmitMs);
                        encodeMetrics.Add("surface_setup", t.SurfaceSetupMs);
                        encodeMetrics.Add("color_submit", t.ColorSubmitMs);
                        encodeMetrics.Add("input_wait", t.InputWaitMs);
                        encodeMetrics.Add("mft_submit", t.SubmitMs);
                        encodeMetrics.Add("output_wait", t.OutputWaitMs);
                        encodeMetrics.Add("packet_pack", t.PackMs);
                        encodeMetrics.Add("native_encode_total", t.TotalMs);
                        encodeMetrics.Add(scaled ? "scaled_surface_setup" : "native_size_surface_setup", t.SurfaceSetupMs);
                        encodeMetrics.Add(scaled ? "scaled_color_submit" : "native_size_color_submit", t.ColorSubmitMs);
                        if (t.GpuTimingValid != 0)
                        {
                            gpuSamples++;
                            encodeMetrics.Add("gpu_upload", t.GpuUploadMs);
                            encodeMetrics.Add("gpu_color", t.GpuColorMs);
                        }
                    }
                    encodeMetrics.Frame(encoded.Data.Length);

                    stage = "frame-metadata";
                    watchdog?.Enter(stage);
                    var frameMetadata = pointerSync ? PointerSyncTracker.StripMetadata(frame.Metadata) : frame.Metadata;
                    if (scaled) frameMetadata = frameMetadata with { DirtyRectangles = [], MoveRectangles = [] };
                    byte[] wireMetadata = pointerEncoder?.Encode(frameMetadata) ?? CaptureMetadataCodec.Encode(frameMetadata);
                    if (capture is DxgiCaptureBackend)
                        dxgiCounters.WirePointerBytes += BinaryPrimitives.ReadInt32LittleEndian(wireMetadata.AsSpan(12));
                    MediaCodec wireCodec = isHybridRefine
                        ? (tiledRgb ? MediaCodec.DeflateBgraTiles : MediaCodec.DeflateBgra)
                        : (tiledRgb ? MediaCodec.DeflateBgraTiles : codec);
                    bool wireHardware = !isHybridRefine && (codec == MediaCodec.Hevc444 || (MediaProtocol.IsStandardVideo(codec) && encoder?.Hardware == true));
                    var packet = new MediaFrame(
                        wireCodec, ++sequence, encoded.Timestamp, encodedWidth, encodedHeight,
                        encoded.KeyFrame, wireHardware,
                        (long)(captureMs * 1000), (long)(encodeMs * 1000), wireMetadata, encoded.Data,
                        frameGeneration, video is null ? 0 : activeVideo.Generation, HevcHdr: wireCodec == MediaCodec.Hevc && encoder?.HevcHdr == true);
                    reportProgress?.Invoke(captureCount, sequence);
                    statusReporter?.ReportIfChanged(packet, isHybridRefine ? MediaCodec.DeflateBgra : codec, encoder, highChromaEncoder, hevc444Encoder, activeVideo, effectiveFps,
                        configuredBitrate, encoderFallback, qualityBudgetExceeded, softwarePacingLimited, bitratePacingLimited,
                        frame.Width, frame.Height);

                    stage = "queue-publish";
                    watchdog?.Enter(stage);
                    long enqueuedAt = Stopwatch.GetTimestamp();
                    if (MediaProtocol.IsHighChromaVideo(packet.Codec)) chromaPacer?.Prepared(enqueuedAt - captureStarted);
                    if (packet.KeyFrame && encoder is not null && !isHybridRefine) windows?.Published(sequence, eligible);
                    // TCP remains active until the sender finishes the candidate's first
                    // key. Pace its predictions on that attempt, releasing on abort or replacement.
                    keyAttempt = packet.KeyFrame ? options.RecoveryAttempt?.Invoke() ?? 0 : 0;
                    if (writes is not null && VideoWriteBarrier.Required(packet.Codec, options.ReliableVideo(), serviceSecure, keyAttempt))
                        barrier = writes;
                    if (!queue.Write(new(packet, enqueuedAt, deltaSource, pauseRevision, matched ? extraKey : 0, barrier)))
                        barrier = null;
                    if (labChart is not null)
                    {
                        long ms = clock.ElapsedMilliseconds;
                        if (packet.Codec == MediaCodec.H264)
                            TraceAvcRefresh(sequence, encoded.Data, packet.KeyFrame, force, forceRequested, firstOutputInstance);
                        if (blurScene == "S" && eligible && ms > 15000) stopUntil = ms + 1500;
                        Console.WriteLine($"lab_blur {sequence} {motionSamples} {(isStaticSettle ? "cached" : paused ? "refresh" : "motion")} " +
                            $"{(packet.KeyFrame ? 1 : 0)} {(force ? 1 : 0)} {(eligible ? 1 : 0)} {encoded.OutputQp?.ToString() ?? "-"} " +
                            $"{packet.Data.Length} {configuredBitrate} {ms} {(long)(encodeMs * 1000)} {effectiveFps} {(matched ? 1 : 0)} {queue.Depth}");
                    }
                    else if (scripted && !staticProbe)
                        Console.WriteLine($"lab_sample {sequence} {motionSamples} {(isStaticSettle ? "cached" : paused ? "refresh" : "motion")} {packet.Data.Length}");
                    watchdog?.Enter("post-publish");
                    if (recovery.FramePublished())
                        HostSessionLog.Write($"pipeline_recovery state=Recovered attempt={recovery.Attempts} completed_frames={sequence} keyframe={encoded.KeyFrame}");
                    if (retireAfterFrame.HasValue) watchdog?.Enter("encoder-retire");
                }
                catch (WindowsSessionUnavailableException error) when (serviceDesktop is not null &&
                    error.Reason is "input-desktop-unavailable" or "input-desktop-unsupported" && !ct.IsCancellationRequested)
                {
                    DisposeCaptureAndEncoder(ref encoder, ref capture);
                    ResetPointer();
                    forceNextKeyFrame = true;
                    ct.WaitHandle.WaitOne(25);
                }
                catch (DisplayTopologyChangedException changed) when (displays?.TopologyEnabled == true && !ct.IsCancellationRequested)
                {
                    displays.Observe(changed.Displays, releaseInput);
                }
                catch (ExternalException error) when (displays?.TopologyEnabled == true && stage == "capture-init" &&
                    PipelineRecovery.IsTopologyInitializationRace(error) && !ct.IsCancellationRequested)
                {
                    if (!recovery.TryBegin(stage, sequence, error)) throw;
                    HostSessionLog.Write($"topology_capture_retry attempt={recovery.Attempts} hresult=0x{error.HResult:X8}");
                    displays.Invalidate(releaseInput);
                    DisposeCaptureAndEncoder(ref encoder, ref capture);
                    ResetPointer();
                    forceNextKeyFrame = true;
                    if (ct.WaitHandle.WaitOne(250)) break;
                }
                catch (ExternalException e) when ((PipelineRecovery.IsDeviceLoss(e) ||
                    (WindowsDesktopSwitch.IsLocalSystemProcess && e.HResult == unchecked((int)0x80070005))) && !ct.IsCancellationRequested)
                {
                    bool retry = recovery.TryBegin(stage, sequence, e);
                    HostSessionLog.Write($"pipeline_recovery state={recovery.State} attempt={recovery.Attempts} stage={stage} completed_frames={sequence} hresult=0x{e.HResult:X8} reason={e.Message} first_stage={recovery.First!.Stage} first_hresult=0x{recovery.First.Error.HResult:X8}");
                    if (!retry) throw;
                    DisposeCaptureAndEncoder(ref encoder, ref capture);
                    ResetPointer();
                    forceNextKeyFrame = true;
                    if (ct.WaitHandle.WaitOne(250)) break;
                }
                catch (ExternalException error) when (stage == "encode-submit" && codec is MediaCodec.Hevc or MediaCodec.Av1 && !ct.IsCancellationRequested)
                {
                    if (encoder?.HevcHdr == true)
                    {
                        hdrFailed = true;
                        HostSessionLog.Write($"hdr_encode_failed fallback=sdr reason={error.Message}");
                    }
                    else if (codec == MediaCodec.Av1)
                    {
                        HostSessionLog.Write($"av1_encode_failed fallback={(tryHevc ? "hevc" : "h264")} reason={error.Message}");
                        tryAv1 = false;
                    }
                    else
                    {
                        HostSessionLog.Write($"hevc_encode_failed fallback=h264 reason={error.Message}");
                        tryHevc = false;
                    }
                    codec = MediaCodec.H264;
                    forceNextKeyFrame = true;
                    encoder?.Dispose(); encoder = null;
                }
                catch (ExternalException error) when (stage == "encode-submit" && encoder?.Hardware == true && !forceSoftware &&
                    !ct.IsCancellationRequested && error.HResult is not (unchecked((int)0x887A0026) or unchecked((int)0x887A0005) or unchecked((int)0x887A0007)))
                {
                    if (encoder.UsesQsv)
                    {
                        HostSessionLog.Write($"qsv_runtime_fallback hresult=0x{error.HResult:X8} fallback=mft");
                        qsvFailed = true;
                        forceNextKeyFrame = true;
                        encoder.Dispose();
                        encoder = null;
                        continue;
                    }
                    HostSessionLog.Write($"recoverable_encoder_error stage={stage} completed_frames={sequence} accepted_setting_mask={accepted} error_type={error.GetType().Name} hresult=0x{error.HResult:X8} reason={error.Message} fallback=software-h264");
                    encoderFallback = EncoderFallbackReason.HardwareFailed;
                    unreportedRuntimeFallback = encoderFallback;
                    forceSoftware = true;
                    forceNextKeyFrame = true;
                    stage = "encoder-runtime-dispose";
                    encoder.Dispose(); encoder = null;
                    // Keep DXGI capture and authenticated transport; reinitialize
                    // software H264 on the next frame, once per session only.
                }
                finally
                {
                    watchdog?.Enter("iteration-end");
                    if (serviceFrame?.Pixels is { Length: > 0 } pixels)
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(pixels);
                }
            }
        }
        catch (Exception error)
        {
            recovery.Fail();
            if (recovery.First is { } original)
                HostSessionLog.Write($"pipeline_recovery state=Failed attempt={recovery.Attempts} first_stage={original.Stage} first_completed_frames={original.CompletedFrames} first_hresult=0x{original.Error.HResult:X8} first_reason={original.Error.Message} terminal_stage={stage} terminal_hresult=0x{error.HResult:X8}");
            producerFailure = error;
            failed(stage, sequence, error); // MUST precede queue completion and sibling cancellation
            HostSessionLog.Write($"producer_error stage={stage} completed_frames={sequence} error_type={error.GetType().Name} hresult=0x{error.HResult:X8} reason={error.Message}");
            queue.Complete(error);
            throw;
        }
        finally
        {
            windows?.Finish("session");
            Exception? cleanupFailure = null;
            void Release(IDisposable? resource, string resourceStage)
            {
                try { resource?.Dispose(); }
                catch (Exception error)
                {
                    cleanupFailure ??= error;
                    failed(resourceStage, sequence, error);
                    queue.Complete(error);
                    HostSessionLog.Write($"cleanup_error stage={resourceStage} error_type={error.GetType().Name} hresult=0x{error.HResult:X8} reason={error.Message}");
                }
            }
            Release(preparing, "encoder-prepare-dispose");
            Release(encoder, "encoder-dispose");
            Release(capture, "capture-dispose");
            if (measureChromaCpu && highChromaEncoder is not null)
            {
                Release(highChromaEncoder, "chroma-encoder-dispose");
                if (highChromaEncoder.WorkerCpuTime is { } cpu)
                    Console.WriteLine(FormattableString.Invariant($"h264_444_worker_cpu_ms={cpu.TotalMilliseconds:F2}"));
            }
            queue.Complete();
            Console.WriteLine($"encode_stages upload_bytes={uploaded} accepted_setting_mask={accepted} gpu_timestamp_samples={gpuSamples} " + encodeMetrics.Report(0, queue.Depth));
            dxgiCounters.LogSummary();
            if (producerFailure is null && cleanupFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
    }
}
