using Android.Media;
using RelaxDesk.Core;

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

    public async Task RunAsync(System.IO.Stream audioStream, CancellationToken ct, Action? onFirstWrite = null,
        int opusBitrate = 0, OpusAudioDatagrams? datagrams = null)
    {
        try
        {
            using var decoder = opusBitrate == 0 ? null : new SystemAudioOpusReceiver();
            AudioTrack output = StartTrack();
            int deviceRecoveries = 0;
            long sequence = 0, timestamp = 0;
            while (!ct.IsCancellationRequested && !disposed)
            {
                var frame = decoder is null
                    ? await AudioProtocol.Read(audioStream, ct).ConfigureAwait(false)
                    : (await decoder.Read(audioStream, ct, datagrams).ConfigureAwait(false)).Frame;
                if (frame.Sequence <= sequence || !frame.Discontinuity && frame.Timestamp100ns < timestamp)
                    throw new InvalidDataException("Replayed or regressed audio");
                sequence = frame.Sequence;
                timestamp = frame.Timestamp100ns;
                if (muted) continue;
                if (frame.Discontinuity)
                {
                    output.Pause();
                    output.Flush();
                    output.Play();
                }
                for (int offset = 0; offset < frame.Data.Length && !muted && !disposed && !ct.IsCancellationRequested;)
                {
                    int written = output.Write(frame.Data, offset, frame.Data.Length - offset, WriteMode.Blocking);
                    const int deadObject = -6; // AudioTrack.ERROR_DEAD_OBJECT
                    if (written == deadObject && deviceRecoveries < 3)
                    {
                        deviceRecoveries++;
                        ReleaseTrack();
                        if (!disposed && !ct.IsCancellationRequested) output = StartTrack();
                        break; // Samples submitted to the lost endpoint are stale.
                    }
                    if (written <= 0 || written % AudioProtocol.FrameBytes != 0)
                        throw new IOException("AudioTrack write failed");
                    offset += written;
                    onFirstWrite?.Invoke();
                    onFirstWrite = null;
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
            .SetUsage(AudioUsageKind.Media)!
            .SetContentType(AudioContentType.Movie)!
            .Build();
        using var format = new AudioFormat.Builder()
            .SetSampleRate(AudioProtocol.Rate)!
            .SetChannelMask(ChannelOut.Stereo)!
            .SetEncoding(Encoding.Pcm16bit)!
            .Build();
        using var builder = new AudioTrack.Builder()
            .SetAudioAttributes(attributes!)
            .SetAudioFormat(format!)
            .SetBufferSizeInBytes(Math.Max(minimumBytes, 2 * SystemAudioFormat.PcmBytes))
            .SetTransferMode(AudioTrackMode.Stream);
        builder.SetPerformanceMode(AudioTrackPerformanceMode.LowLatency);
        var output = builder.Build();
        track = output;
        output.Play();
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
