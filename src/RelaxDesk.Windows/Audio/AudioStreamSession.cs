using System.Diagnostics;
using System.Threading.Channels;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public interface IAudioEndpoint:IDisposable
{
    bool IsDefaultDevice();AudioFrame? Read();int Write(ReadOnlySpan<byte> samples);void Flush();
    (double Frames, long Timestamp100ns)? ReadPlaybackPosition() => null;
}

// Owns only an optional audio stream. Never cancels the parent screen session.
public sealed class AudioStreamSession:IAsyncDisposable
{
    readonly Stream stream;readonly bool sending;readonly Func<IAudioEndpoint> factory;
    readonly CancellationTokenSource lifetime;readonly Action<string>? log;
    readonly Channel<AudioFrame> outgoing;
    readonly AudioJitterBuffer incoming=new();
    readonly TaskCompletionSource deviceDone=new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Task transport;
    readonly AudioFrameWindows? captured, sent, received, written, suppressed, late, sendQueueDropped;
    readonly AudioWriteWindows? transportWrites;
    readonly bool useOpus;
    readonly OpusAudioDatagrams? datagrams;
    int targetBitrate, opusLossPercent;
    double volume=1;int muted,flush;
    readonly Action<double>? estimatedSkewMeasured;
    readonly bool synchronizeVideo;readonly AudioPlaybackClock clock;
    public Task Completion{get;}
    public string? Failure{get;private set;}
    public bool TransportInterrupted { get; private set; }
    long packets;
    public long Packets => Interlocked.Read(ref packets);
    long payloadBytes, plcFrames, fecFrames, outgoingDrops;
    public AudioSendQueueStatistics ReadSendQueue() => new(outgoing.Reader.Count, Interlocked.Read(ref outgoingDrops));
    public bool UsesDatagrams => datagrams is not null;
    public long PayloadBytes => Interlocked.Read(ref payloadBytes);
    public long PlcFrames => Interlocked.Read(ref plcFrames);
    public long FecFrames => Interlocked.Read(ref fecFrames);
    public long LateFrames => Interlocked.Read(ref lateDrops);
    public int BufferedFrames => incoming.BufferedFrames;
    public int DeviceRecoveries => Volatile.Read(ref deviceRestarts);
    public long SuppressedSilentFrames => Interlocked.Read(ref suppressedSilent);
    long lateDrops,suppressedSilent;int deviceRestarts;
    int stopped,disposed;
    void Log(string value){try{log?.Invoke(value);}catch{/* Optional diagnostics cannot terminate the screen session. */}}
    public AudioStreamSession(Stream stream,bool sending,Func<IAudioEndpoint> factory,CancellationToken parent,Action<string>? log=null,bool synchronizeVideo=false,Action<string>? frameDiagnostic=null,int opusBitrate=0,OpusAudioDatagrams? datagrams=null,Action<double>? estimatedSkewMeasured=null,AudioPlaybackClock? playbackClock=null)
    {
        useOpus = opusBitrate != 0;
        this.datagrams = datagrams;
        this.estimatedSkewMeasured = estimatedSkewMeasured;
        clock = playbackClock ?? new();
        targetBitrate = opusBitrate;
        this.stream=stream;this.sending=sending;this.factory=factory;this.log=log;this.synchronizeVideo=synchronizeVideo;lifetime=CancellationTokenSource.CreateLinkedTokenSource(parent);
        if (frameDiagnostic is not null)
        {
            void Report(string line)
            {
                try { frameDiagnostic(line); }
                catch { /* Optional diagnostics cannot terminate the audio session. */ }
            }
            if (sending)
            {
                captured = new("captured", Report);
                sent = new("sent", Report);
                suppressed = new("silence_suppressed", Report);
                sendQueueDropped = new("send_queue_dropped", Report);
                transportWrites = new(Report);
            }
            else
            {
                received = new("received", Report);
                written = new("wasapi_written", Report);
                late = new("late_dropped", Report);
            }
        }
        // DropOldest invokes the callback on the capture producer, so the
        // queue-drop window has the same owner as the capture window.
        outgoing = Channel.CreateBounded<AudioFrame>(new BoundedChannelOptions(AudioSendQueueStatistics.Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        }, sending ? frame =>
        {
            Interlocked.Increment(ref outgoingDrops);
            sendQueueDropped?.Add(frame.Timestamp100ns, 0, frame.Frames);
        } : null);
        transport=Task.Run(Transport);
        var thread=new Thread(Device){IsBackground=true,Name=sending?"RelaxDesk audio capture":"RelaxDesk audio playback"};thread.SetApartmentState(ApartmentState.STA);thread.Start();
        Completion=Join();
    }
    public void SetOpusBitrate(int bitrate)
    {
        if (!sending || !useOpus) throw new InvalidOperationException("Opus capture is not active");
        if (bitrate is < 64000 or > 256000) throw new ArgumentOutOfRangeException(nameof(bitrate));
        Volatile.Write(ref targetBitrate, bitrate);
    }

    public void SetOpusLossPercent(int percent)
    {
        if (datagrams is null || !sending || !useOpus) throw new InvalidOperationException("Opus datagram capture is not active");
        if (percent is < 0 or > 20) throw new ArgumentOutOfRangeException(nameof(percent));
        Volatile.Write(ref opusLossPercent, percent);
    }

    public void SetVolume(double value,bool mute)
    {
        if(!double.IsFinite(value)||value is <0 or >1)throw new ArgumentOutOfRangeException(nameof(value));
        Volatile.Write(ref volume,value);if(Interlocked.Exchange(ref muted,mute?1:0)!=(mute?1:0))Interlocked.Increment(ref flush);
    }
    public void Stop()
    {
        if(Interlocked.Exchange(ref stopped,1)!=0)return;
        try{lifetime.Cancel();}catch(Exception e){Log($"audio_cancel_failed error_type={e.GetType().Name}");}
        try{stream.Dispose();}catch(Exception e){Log($"audio_close_failed error_type={e.GetType().Name}");}
    }
    public void VideoPresented(long timestamp100ns)=>clock.Presented(timestamp100ns,(long)(Stopwatch.GetTimestamp()*(10_000_000d/Stopwatch.Frequency)));
    void Fail(Exception error)
    {
        if(!lifetime.IsCancellationRequested){Failure=error.GetType().Name;Log($"audio_disabled stage={(sending?"capture-send":"receive-play")} error_type={Failure} hresult=0x{error.HResult:X8}");}
        Stop();
    }
    async Task Transport()
    {
        Task standbyWatch = datagrams is null ? Task.CompletedTask : WatchDatagramStandby();
        Task heartbeats = datagrams is not null && sending ? SendAudioHeartbeats(datagrams) : Task.CompletedTask;
        try
        {
            if(sending)
            {
                using var opus = useOpus ? new SystemAudioOpusSender() : null;
                void RecordOpusPacket(long timestamp, int bytes)
                {
                    Interlocked.Increment(ref packets);
                    Interlocked.Add(ref payloadBytes, bytes);
                    sent?.Add(timestamp, 0, SystemAudioFormat.FrameSamples);
                }
                Action<long, int> recordOpusPacket = RecordOpusPacket;
                Action<long, TimeSpan, bool>? reportOpusWrite = transportWrites is { } writes ? writes.Add : null;
                long lastSent=0;
                await foreach(var frame in outgoing.Reader.ReadAllAsync(lifetime.Token))
                {
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                    var outgoingFrame = frame with { Discontinuity = frame.Discontinuity || frame.Sequence != lastSent + 1 };
                    lastSent = frame.Sequence;
                    if (opus is not null)
                    {
                        await opus.Send(stream, frame, outgoingFrame.Discontinuity, Volatile.Read(ref targetBitrate),
                            recordOpusPacket, deadline.Token, datagrams, Volatile.Read(ref opusLossPercent), reportOpusWrite);
                        continue;
                    }

                    long started = transportWrites is null ? 0 : Stopwatch.GetTimestamp();
                    bool completed = false;
                    try
                    {
                        await AudioProtocol.Write(stream, outgoingFrame, deadline.Token);
                        completed = true;
                    }
                    finally
                    {
                        transportWrites?.Add(frame.Timestamp100ns, Stopwatch.GetElapsedTime(started), completed);
                    }
                    Interlocked.Increment(ref packets);Interlocked.Add(ref payloadBytes, frame.Data.Length);
                    sent?.Add(frame.Timestamp100ns, 0, frame.Frames);
                }
            }
            else
            {
                using var opus = useOpus ? new SystemAudioOpusReceiver() : null;
                while (!lifetime.IsCancellationRequested)
                {
                    AudioFrame frame;
                    int bytes;
                    if (opus is null)
                    {
                        frame = await AudioProtocol.Read(stream, lifetime.Token);
                        bytes = frame.Data.Length;
                    }
                    else
                    {
                        var decoded = await opus.Read(stream, lifetime.Token, datagrams);
                        frame = decoded.Frame;
                        bytes = decoded.Bytes;
                        if (decoded.Fec) Interlocked.Increment(ref fecFrames);
                        else if (bytes == 0) Interlocked.Increment(ref plcFrames);
                    }
                    incoming.Push(frame);
                    Interlocked.Increment(ref packets);
                    Interlocked.Add(ref payloadBytes, bytes);
                    if (bytes != 0) received?.Add(frame.Timestamp100ns, 0, frame.Frames);
                }
            }
        }
        catch(Exception e)
        {
            if (!lifetime.IsCancellationRequested &&
                e is IOException or System.Net.Sockets.SocketException or OperationCanceledException)
                TransportInterrupted = true;
            Fail(e);
        }
        finally
        {
            Stop();
            datagrams?.Retire();
            await Task.WhenAll(standbyWatch, heartbeats);
            sent?.Flush();
            transportWrites?.Flush();
            received?.Flush();
        }
    }
    async Task WatchDatagramStandby()
    {
        try
        {
            await stream.ReadExactlyAsync(new byte[1], lifetime.Token);
            throw new IOException("Unexpected data on the audio datagram standby attachment");
        }
        catch (Exception error) { DatagramInterrupted(error); }
    }

    async Task SendAudioHeartbeats(OpusAudioDatagrams path)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                await path.SendHeartbeat(deadline.Token);
            }
        }
        catch (Exception error) { DatagramInterrupted(error); }
    }

    void DatagramInterrupted(Exception error)
    {
        if (lifetime.IsCancellationRequested) return;
        TransportInterrupted = true;
        Fail(error);
    }

    void Device()
    {
        byte[]? gainBuffer = null;
        var drift = sending ? null : new AudioDriftCorrector();
        byte[] scratch = sending ? [] : new byte[AudioDriftCorrector.ScratchBytes];
        ReadOnlyMemory<byte> playbackSamples = default;
        long lastPosition = 0;
        IAudioEndpoint? endpoint=null;int retries=0,seenFlush=0,silentStreak=0;long sequence=0,lastTimestamp=0;
        AudioFrame? pending=null;int offset=0;long lastCheck=0,seenDiscontinuity=0;bool discontinuity=true,invalidated=false;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();endpoint=factory();
            while(!lifetime.IsCancellationRequested)
            {
                long now=Stopwatch.GetTimestamp();
                if((now-lastCheck)/(double)Stopwatch.Frequency>=0.25)
                {
                    lastCheck=now;
                    bool current;
                    try{current=!invalidated&&endpoint.IsDefaultDevice();}
                    catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult) is 0x88890004 or 0x80070490){current=false;}
                    if(!current)
                    {
                        endpoint.Dispose();endpoint=null;
                        while(endpoint is null)
                        {
                            if(retries++>=3)throw new IOException("Audio device recovery exhausted");
                            deviceRestarts=retries;
                            lifetime.Token.ThrowIfCancellationRequested();if(lifetime.Token.WaitHandle.WaitOne(100*retries))lifetime.Token.ThrowIfCancellationRequested();
                            try{endpoint=factory();}
                            catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult) is 0x88890004 or 0x80070490 or 0x88890010){Log($"audio_device_retry attempt={retries}");}
                        }
                        invalidated=false;discontinuity=true;silentStreak=0;pending=null;drift?.Reset();incoming.Flush();continue;
                    }
                }
                if(sending)
                {
                    AudioFrame? frame;
                    try{frame=endpoint.Read();}
                    catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult)==0x88890004){invalidated=true;lastCheck=0;continue;}
                    if(frame is not null)
                    {
                        captured?.Add(frame.Timestamp100ns, 0, frame.Frames);
                        suppressed?.Advance(frame.Timestamp100ns);
                        if(frame.Timestamp100ns>=lastTimestamp)
                        {
                            lastTimestamp=frame.Timestamp100ns;
                            if(AudioProtocol.IsSilent(frame.Data))
                            {
                                if(++silentStreak>2)
                                {
                                    Interlocked.Increment(ref suppressedSilent);
                                    suppressed?.Add(frame.Timestamp100ns, 0, frame.Frames);
                                    discontinuity=true;
                                    continue;
                                }
                            }
                            else silentStreak=0;
                            outgoing.Writer.TryWrite(frame with{Sequence=++sequence,Discontinuity=discontinuity||frame.Discontinuity});discontinuity=false;
                            sendQueueDropped?.Advance(frame.Timestamp100ns);
                        }
                        // Drain the capture backlog before polling again. One
                        // sleep per device packet falls behind small periods.
                        continue;
                    }
                }
                else
                {
                    long boundary=incoming.DiscontinuitySequence;
                    if(seenDiscontinuity!=boundary)
                    {
                        seenDiscontinuity=boundary;
                        drift!.Reset();
                        // Push already removed older queued packets. Preserve the
                        // new packet and any newer samples while clearing stale
                        // partially submitted/device-buffered sound.
                        if(pending is not null&&pending.Sequence<boundary)pending=null;
                        try{endpoint.Flush();}catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult)==0x88890004){invalidated=true;lastCheck=0;continue;}
                    }
                    int requestedFlush=Volatile.Read(ref flush);
                    if(seenFlush!=requestedFlush)
                    {
                        seenFlush=requestedFlush;incoming.Flush();pending=null;drift!.Reset();
                        try{endpoint.Flush();}catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult)==0x88890004){invalidated=true;lastCheck=0;continue;}
                    }
                    if(Volatile.Read(ref muted)!=0){incoming.Flush();pending=null;}
                    else
                    {
                        if (pending is null && incoming.TryTake(out pending))
                        {
                            offset = 0;
                            if (Stopwatch.GetElapsedTime(lastPosition, now) >= TimeSpan.FromSeconds(5))
                            {
                                lastPosition = now;
                                if (endpoint.ReadPlaybackPosition() is { } position)
                                    drift!.ObserveOutput(position.Frames, position.Timestamp100ns);
                            }
                            int adjusted = drift!.Correct(pending!, scratch);
                            playbackSamples = adjusted < 0 ? pending!.Data : scratch.AsMemory(0, adjusted);
                            if (playbackSamples.IsEmpty) pending = null;
                        }
                        if(pending is not null)
                        {
                            double skew = double.NaN;
                            var timing = synchronizeVideo
                                ? clock.Decide(pending.Timestamp100ns + (long)offset / AudioProtocol.FrameBytes * 10_000_000 / AudioProtocol.Rate,
                                    (long)(now * (10_000_000d / Stopwatch.Frequency)), out skew)
                                : AudioTiming.Play;
                            if(timing==AudioTiming.Drop)
                            {
                                Interlocked.Increment(ref lateDrops);
                                late?.Add(pending.Timestamp100ns, offset / AudioProtocol.FrameBytes,
                                    (playbackSamples.Length - offset) / AudioProtocol.FrameBytes);
                                pending=null;
                                continue;
                            }
                            if(timing==AudioTiming.Wait){if(lifetime.Token.WaitHandle.WaitOne(5))break;continue;}
                            late?.Advance(pending.Timestamp100ns);
                            ReadOnlySpan<byte> samples = playbackSamples.Span.Slice(offset, Math.Min(playbackSamples.Length - offset,
                                AudioProtocol.MaximumFrames * AudioProtocol.FrameBytes));
                            double gain = Volatile.Read(ref volume);
                            if (gain != 1)
                            {
                                gainBuffer ??= new byte[AudioProtocol.MaximumFrames * AudioProtocol.FrameBytes];
                                Span<byte> output = gainBuffer.AsSpan(0, samples.Length);
                                AudioProtocol.ApplyGain(samples, output, gain, muted: false);
                                samples = output;
                            }
                            int written;
                            try{written=endpoint.Write(samples);}catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult)==0x88890004){invalidated=true;lastCheck=0;continue;}
                            if(written<0||written>samples.Length||written%4!=0)throw new IOException("Invalid audio render progress");
                            this.written?.Add(pending.Timestamp100ns, offset / AudioProtocol.FrameBytes,
                                written / AudioProtocol.FrameBytes);
                            offset+=written;if(offset==playbackSamples.Length)pending=null;
                            // Refill available WASAPI capacity immediately, even
                            // across packet/partial-write boundaries. A 5ms wait
                            // can last a full Windows timer tick (~15.6ms), slower
                            // than the 10ms packets supplied by many endpoints.
                            if (written > 0)
                            {
                                if (double.IsFinite(skew)) estimatedSkewMeasured?.Invoke(Math.Abs(skew));
                                continue;
                            }
                        }
                    }
                }
                if(lifetime.Token.WaitHandle.WaitOne(5))break;
            }
        }
        catch(Exception e){Fail(e);}
        finally
        {
            captured?.Flush();suppressed?.Flush();sendQueueDropped?.Flush();written?.Flush();late?.Flush();
            try{endpoint?.Dispose();}catch(Exception e){Fail(e);}
            outgoing.Writer.TryComplete();incoming.Flush();deviceDone.TrySetResult();
        }
    }
    async Task Join(){await Task.WhenAll(transport,deviceDone.Task);Log($"audio_session role={(sending?"capture":"playback")} packets={Packets} codec={(useOpus?"opus":"pcm")} transport={(datagrams is null ? "reliable" : "quic-datagram")} application_payload_bytes={PayloadBytes} plc={PlcFrames} fec={FecFrames} suppressed_silent_frames={SuppressedSilentFrames} send_queue_depth={outgoing.Reader.Count} device_retries={deviceRestarts} late_drops={lateDrops} buffered_frames={incoming.BufferedFrames}");}
    public async ValueTask DisposeAsync(){if(Interlocked.Exchange(ref disposed,1)!=0){await Completion;return;}Stop();await Completion;lifetime.Dispose();}
}
