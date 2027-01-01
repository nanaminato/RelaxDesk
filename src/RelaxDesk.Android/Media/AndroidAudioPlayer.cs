using Android.Media;
using System.Diagnostics;
using RelaxDesk.Core.Audio;

namespace RelaxDesk.Mobile;

/// <summary>
/// Low-latency native Android AudioTrack player for RelaxDesk 48 kHz stereo audio.
/// Isolated from the video and control pipelines so audio errors never disrupt desktop control.
/// </summary>
internal sealed class AndroidAudioPlayer : IDisposable
{
    AudioTrack? track;
    volatile bool muted;
    volatile bool disposed;
    volatile OpusAudioDatagrams? activeDatagrams;
    public OpusAudioDatagrams.Statistics? Statistics => activeDatagrams?.ReadStatistics();

    public bool Muted
    {
        get => muted;
        set
        {
            muted = value;
            if (value)
            {
                try { track?.Flush(); } catch { }
            }
        }
    }

    internal readonly record struct PlaybackSample(long SourceFrames, long WrittenFrames, long Timestamp100ns,
        long LocalTimestamp100ns, double CorrectionPpm, int DeviceTimestampSamples, int DeviceRecoveries);

    public async Task RunAsync(System.IO.Stream audioStream, CancellationToken ct, Action? onFirstWrite = null,
        int opusBitrate = 0, OpusAudioDatagrams? datagrams = null, Action<PlaybackSample>? report = null,
        Action<long, double>? playbackMeasured = null)
    {
        try
        {
            using var decoder = opusBitrate == 0 ? null : new SystemAudioOpusReceiver();
            activeDatagrams = datagrams;
            AudioTrack output = StartTrack();
            var drift = new AudioDriftCorrector();
            var watermark = new RelaxDesk.Mobile.Media.AudioPlaybackWatermark();
            byte[] scratch = new byte[AudioDriftCorrector.ScratchBytes];
            using var deviceTime = new AudioTimestamp();
            long lastPosition = 0;
            uint previousPosition = 0;
            long extendedPosition = 0;
            uint trackFrames = 0;
            int deviceRecoveries = 0;
            long sequence = 0, timestamp = 0;
            long sourceFrames = 0, writtenFrames = 0, lastReport = Stopwatch.GetTimestamp();
            int deviceTimestampSamples = 0;
            bool startedPlaying = false;
            while (!ct.IsCancellationRequested && !disposed)
            {
                var frame = decoder is null
                    ? await AudioProtocol.Read(audioStream, ct).ConfigureAwait(false)
                    : (await decoder.Read(audioStream, ct, datagrams).ConfigureAwait(false)).Frame;
                if (frame.Sequence <= sequence || !frame.Discontinuity && frame.Timestamp100Ns < timestamp)
                    throw new InvalidDataException("Replayed or regressed audio");
                sequence = frame.Sequence;
                timestamp = frame.Timestamp100Ns;
                if (muted) { drift.Reset(); watermark.Reset(); continue; }
                if (!startedPlaying)
                {
                    output.Play();
                    startedPlaying = true;
                }
                if (frame.Discontinuity)
                {
                    drift.Reset();
                    watermark.Reset();
                    previousPosition = 0;
                    extendedPosition = 0;
                    output.Pause();
                    output.Flush();
                    trackFrames = 0;
                    output.Play();
                }

                // Evaluate AudioTrack playback backlog before writing to avoid permanently pinned latency
                uint headPos = (uint)output.PlaybackHeadPosition;
                bool playbackStarted = writtenFrames > 0 && headPos > 0;
                uint queuedBeforeWrite = unchecked(trackFrames - headPos);
                double queuedBeforeWriteMs = queuedBeforeWrite <= AudioProtocol.Rate * 5
                    ? queuedBeforeWrite * 1000d / AudioProtocol.Rate
                    : -1d;
                var backlogAction = watermark.Evaluate(queuedBeforeWriteMs, playbackStarted);
                if (backlogAction == RelaxDesk.Mobile.Media.AudioBacklogAction.DropFrame)
                {
                    sourceFrames += frame.Frames;
                    continue;
                }
                if (backlogAction == RelaxDesk.Mobile.Media.AudioBacklogAction.FlushAndPlay)
                {
                    drift.Reset();
                    previousPosition = 0;
                    extendedPosition = 0;
                    output.Pause();
                    output.Flush();
                    trackFrames = 0;
                    output.Play();
                    if (DiagnosticLogPreference.Enabled)
                        global::Android.Util.Log.Info("RelaxDeskAudio",
                            $"audio_backlog_flush queued_ms={queuedBeforeWriteMs:0.0} flushes={watermark.HardFlushes} drops={watermark.DroppedFrames}");
                }
                long now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(lastPosition, now) >= TimeSpan.FromSeconds(10))
                {
                    lastPosition = now;
                    if (output.GetTimestamp(deviceTime))
                    {
                        uint position = (uint)deviceTime.FramePosition;
                        extendedPosition += unchecked(position - previousPosition);
                        previousPosition = position;
                        drift.ObserveOutput(extendedPosition, deviceTime.NanoTime / 100);
                        deviceTimestampSamples++;
                    }
                }
                int correctedBytes = drift.Correct(frame, scratch);
                byte[] samples = correctedBytes < 0 ? frame.Data : scratch;
                int length = correctedBytes < 0 ? frame.Data.Length : correctedBytes;
                sourceFrames += frame.Frames;
                long firstWrite = 0;
                for (int offset = 0; offset < length && !muted && !disposed && !ct.IsCancellationRequested;)
                {
                    long submission = report is not null && offset == 0 ? Stopwatch.GetTimestamp() : 0;
                    int written = output.Write(samples, offset, length - offset, WriteMode.Blocking);
                    const int deadObject = -6; // AudioTrack.ERROR_DEAD_OBJECT
                    if (written == deadObject && deviceRecoveries < 3)
                    {
                        deviceRecoveries++;
                        trackFrames = 0;
                        drift.Reset();
                        previousPosition = 0;
                        extendedPosition = 0;
                        ReleaseTrack();
                        startedPlaying = false;
                        if (!disposed && !ct.IsCancellationRequested) output = StartTrack();
                        break; // Samples submitted to the lost endpoint are stale.
                    }
                    if (written <= 0 || written % AudioProtocol.FrameBytes != 0)
                        throw new IOException("AudioTrack write failed");
                    if (offset == 0)
                    {
                        firstWrite = submission;
                        if (playbackMeasured is not null)
                        {
                            uint queued = unchecked(trackFrames - (uint)output.PlaybackHeadPosition);
                            if (queued <= AudioProtocol.Rate * 5)
                                playbackMeasured(frame.Timestamp100Ns, queued * 1000d / AudioProtocol.Rate);
                        }
                    }
                    trackFrames += (uint)(written / AudioProtocol.FrameBytes);
                    writtenFrames += written / AudioProtocol.FrameBytes;
                    offset += written;
                    onFirstWrite?.Invoke();
                    onFirstWrite = null;
                }
                if (report is not null && firstWrite != 0 && Stopwatch.GetElapsedTime(lastReport, firstWrite) >= TimeSpan.FromSeconds(5))
                {
                    lastReport = firstWrite;
                    report(new(sourceFrames, writtenFrames, frame.Timestamp100Ns,
                        (long)(firstWrite * (10_000_000d / Stopwatch.Frequency)), drift.CorrectionPpm, deviceTimestampSamples, deviceRecoveries));
                    if (DiagnosticLogPreference.Enabled)
                    {
                        var dg = datagrams?.ReadStatistics();
                        string dgInfo = dg is { } s ? $" dg_target_ms={s.TargetMs:0.0} dg_buf_ms={s.BufferedMs} dg_lost={s.Lost} dg_reord={s.Reordered}" +
                            $" dg_evicted={s.Evicted} dg_resync={s.Resyncs} dg_plc={s.Plc} dg_fec={s.Fec} dg_decoded={s.Decoded} dg_direct_pct={s.DirectDecodePercent:F1}" : "";
                        global::Android.Util.Log.Info("RelaxDeskAudio",
                            $"audio_watermark queued_ms={queuedBeforeWriteMs:0.0} drops={watermark.DroppedFrames} flushes={watermark.HardFlushes} underruns={output.UnderrunCount}{dgInfo}");
                    }
                }
            }
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            if (DiagnosticLogPreference.Enabled)
                global::Android.Util.Log.Warn("RelaxDeskAudio", $"Audio playback stopped: {ex.GetType().Name}");
        }
        finally
        {
            datagrams?.Retire();
            ReleaseTrack();
        }
    }

    AudioTrack StartTrack()
    {
        int minimumBytes = AudioTrack.GetMinBufferSize(AudioProtocol.Rate, ChannelOut.Stereo, Encoding.Pcm16bit);
        if (minimumBytes <= 0) minimumBytes = AudioProtocol.Rate * AudioProtocol.FrameBytes / 20;
        using var attributes = new AudioAttributes.Builder()
            .SetUsage(AudioUsageKind.Game)!
            .SetContentType(AudioContentType.Music)!
            .Build();
        using var format = new AudioFormat.Builder()
            .SetSampleRate(AudioProtocol.Rate)!
            .SetChannelMask(ChannelOut.Stereo)!
            .SetEncoding(Encoding.Pcm16bit)!
            .Build();
        // Prefer a compact 40 ms (2 x 20 ms) buffer for LowLatency Fast Track; GetMinBufferSize
        // often returns the Normal Mixer floor (80+ ms). Fall back if the device rejects it.
        int compactBytes = 2 * SystemAudioFormat.PcmBytes;
        int requestedBytes = compactBytes;
        AudioTrack output;
        try
        {
            using var builder = new AudioTrack.Builder()
                .SetAudioAttributes(attributes!)
                .SetAudioFormat(format!)
                .SetBufferSizeInBytes(compactBytes)
                .SetTransferMode(AudioTrackMode.Stream);
            builder.SetPerformanceMode(AudioTrackPerformanceMode.LowLatency);
            output = builder.Build();
        }
        catch
        {
            requestedBytes = Math.Max(minimumBytes, compactBytes);
            using var builder = new AudioTrack.Builder()
                .SetAudioAttributes(attributes!)
                .SetAudioFormat(format!)
                .SetBufferSizeInBytes(requestedBytes)
                .SetTransferMode(AudioTrackMode.Stream);
            builder.SetPerformanceMode(AudioTrackPerformanceMode.LowLatency);
            output = builder.Build();
        }
        if (DiagnosticLogPreference.Enabled)
        {
            double bufferMs = output.BufferSizeInFrames * 1000d / AudioProtocol.Rate;
            global::Android.Util.Log.Info("RelaxDeskAudio",
                $"audio_track_started min_bytes={minimumBytes} req_bytes={requestedBytes} actual_frames={output.BufferSizeInFrames} actual_ms={bufferMs:0.0} perf_mode={output.PerformanceMode} rate={output.SampleRate}");
        }
        track = output;
        return output;
    }

    void ReleaseTrack()
    {
        var t = Interlocked.Exchange(ref track, null);
        if (t is null) return;
        try { t.Stop(); } catch { }
        try { t.Release(); } catch { }
        try { t.Dispose(); } catch { }
    }

    public void Dispose()
    {
        disposed = true;
        ReleaseTrack();
    }
}
