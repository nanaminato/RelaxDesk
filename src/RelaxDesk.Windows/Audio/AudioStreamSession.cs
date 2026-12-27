using System.Diagnostics;
using System.Threading.Channels;
using RelaxDesk.Core.Audio;
using RelaxDesk.Core.Transport;

namespace RelaxDesk.Windows.Audio;

public interface IAudioEndpoint:IDisposable
{
    bool IsDefaultDevice();AudioFrame? Read();int Write(ReadOnlySpan<byte> samples);void Flush();
    (double Frames, long Timestamp100ns)? ReadPlaybackPosition() => null;
}

// Owns only an optional audio stream. Never cancels the parent screen session.
public sealed class AudioStreamSession:IAsyncDisposable
{
    public Action<long, double>? PlaybackMeasured { get; init; }
    private readonly Stream _stream;
    private readonly bool _sending;
    private readonly Func<IAudioEndpoint> _factory;
    private readonly CancellationTokenSource _lifetime;
    private readonly Action<string>? _log;
    private readonly Channel<AudioFrame> _outgoing;
    private readonly AudioJitterBuffer _incoming=new();
    private readonly TaskCompletionSource _deviceDone=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _transport;
    private readonly AudioFrameWindows? _captured, _sent, _received, _written, _suppressed, _late, _sendQueueDropped;
    private readonly AudioWriteWindows? _transportWrites;
    private readonly bool _useOpus;
    private readonly OpusAudioDatagrams? _datagrams;
    private int _targetBitrate, _opusLossPercent;
    private double _volume=1;
    private int _muted,_flush;
    private readonly Action<double>? _estimatedSkewMeasured;
    private readonly bool _synchronizeVideo;
    private readonly AudioPlaybackClock _clock;
    public Task Completion{get;}
    public string? Failure{get;private set;}
    public bool TransportInterrupted { get; private set; }
    private long _packets;
    public long Packets => Interlocked.Read(ref _packets);
    private long _payloadBytes, _plcFrames, _fecFrames, _outgoingDrops;
    public AudioSendQueueStatistics ReadSendQueue() => new(_outgoing.Reader.Count, Interlocked.Read(ref _outgoingDrops));
    public bool UsesDatagrams => _datagrams is not null;
    public long PayloadBytes => Interlocked.Read(ref _payloadBytes);
    public long PlcFrames => Interlocked.Read(ref _plcFrames);
    public long FecFrames => Interlocked.Read(ref _fecFrames);
    public long LateFrames => Interlocked.Read(ref _lateDrops);
    public int BufferedFrames => _incoming.BufferedFrames;
    public int DeviceRecoveries => Volatile.Read(ref _deviceRestarts);
    public long SuppressedSilentFrames => Interlocked.Read(ref _suppressedSilent);
    private long _lateDrops,_suppressedSilent;
    private int _deviceRestarts;
    private int _stopped,_disposed;
    private void Log(string value){try{_log?.Invoke(value);}catch{/* Optional diagnostics cannot terminate the screen session. */}}
    public AudioStreamSession(Stream stream,bool sending,Func<IAudioEndpoint> factory,CancellationToken parent,Action<string>? log=null,bool synchronizeVideo=false,Action<string>? frameDiagnostic=null,int opusBitrate=0,OpusAudioDatagrams? datagrams=null,Action<double>? estimatedSkewMeasured=null,AudioPlaybackClock? playbackClock=null)
    {
        _useOpus = opusBitrate != 0;
        _datagrams = datagrams;
        _estimatedSkewMeasured = estimatedSkewMeasured;
        _clock = playbackClock ?? new();
        _targetBitrate = opusBitrate;
        _stream=stream;_sending=sending;_factory=factory;_log=log;_synchronizeVideo=synchronizeVideo;_lifetime=CancellationTokenSource.CreateLinkedTokenSource(parent);
        if (frameDiagnostic is not null)
        {
            void Report(string line)
            {
                try { frameDiagnostic(line); }
                catch { /* Optional diagnostics cannot terminate the audio session. */ }
            }
            if (sending)
            {
                _captured = new("captured", Report);
                _sent = new("sent", Report);
                _suppressed = new("silence_suppressed", Report);
                _sendQueueDropped = new("send_queue_dropped", Report);
                _transportWrites = new(Report);
            }
            else
            {
                _received = new("received", Report);
                _written = new("wasapi_written", Report);
                _late = new("late_dropped", Report);
            }
        }
        // DropOldest invokes the callback on the capture producer, so the
        // queue-drop window has the same owner as the capture window.
        _outgoing = Channel.CreateBounded<AudioFrame>(new BoundedChannelOptions(AudioSendQueueStatistics.Capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        }, sending ? frame =>
        {
            Interlocked.Increment(ref _outgoingDrops);
            _sendQueueDropped?.Add(frame.Timestamp100Ns, 0, frame.Frames);
        } : null);
        _transport=Task.Run(Transport);
        var thread=new Thread(Device){IsBackground=true,Name=sending?"RelaxDesk audio capture":"RelaxDesk audio playback"};thread.SetApartmentState(ApartmentState.STA);thread.Start();
        Completion=Join();
    }
    public void SetOpusBitrate(int bitrate)
    {
        if (!_sending || !_useOpus) throw new InvalidOperationException("Opus capture is not active");
        if (bitrate is < SystemAudioFormat.MinimumOpusBitrate or > SystemAudioFormat.MaximumOpusBitrate)
            throw new ArgumentOutOfRangeException(nameof(bitrate));
        Volatile.Write(ref _targetBitrate, bitrate);
    }

    public void SetOpusLossPercent(int percent)
    {
        if (_datagrams is null || !_sending || !_useOpus) throw new InvalidOperationException("Opus datagram capture is not active");
        if (percent is < 0 or > SystemAudioFormat.MaximumOpusLossPercent)
            throw new ArgumentOutOfRangeException(nameof(percent));
        Volatile.Write(ref _opusLossPercent, percent);
    }

    public BandwidthCoordinator? Bandwidth { get; init; }
    public Func<bool>? SuppressCapture { get; init; }

    public void SetVolume(double value,bool mute)
    {
        if(!double.IsFinite(value)||value is <0 or >1)throw new ArgumentOutOfRangeException(nameof(value));
        Volatile.Write(ref _volume,value);if(Interlocked.Exchange(ref _muted,mute?1:0)!=(mute?1:0))Interlocked.Increment(ref _flush);
    }
    public void Stop()
    {
        if(Interlocked.Exchange(ref _stopped,1)!=0)return;
        try{_lifetime.Cancel();}catch(Exception e){Log($"audio_cancel_failed error_type={e.GetType().Name}");}
        try{_stream.Dispose();}catch(Exception e){Log($"audio_close_failed error_type={e.GetType().Name}");}
    }
    public void VideoPresented(long timestamp100Ns)=>_clock.Presented(timestamp100Ns,(long)(Stopwatch.GetTimestamp()*(10_000_000d/Stopwatch.Frequency)));

    private void Fail(Exception error)
    {
        if(!_lifetime.IsCancellationRequested){Failure=error.GetType().Name;Log($"audio_disabled stage={(_sending?"capture-send":"receive-play")} error_type={Failure} hresult=0x{error.HResult:X8}");}
        Stop();
    }

    private async Task Transport()
    {
        Task standbyWatch = _datagrams is null ? Task.CompletedTask : WatchDatagramStandby();
        Task heartbeats = _datagrams is not null && _sending ? SendAudioHeartbeats(_datagrams) : Task.CompletedTask;
        try
        {
            if(_sending)
            {
                using var opus = _useOpus ? new SystemAudioOpusSender() : null;
                void RecordOpusPacket(long timestamp, int bytes)
                {
                    Interlocked.Increment(ref _packets);
                    Interlocked.Add(ref _payloadBytes, bytes);
                    _sent?.Add(timestamp, 0, SystemAudioFormat.FrameSamples);
                }
                Action<long, int> recordOpusPacket = RecordOpusPacket;
                Action<long, TimeSpan, bool>? reportOpusWrite = _transportWrites is { } writes ? writes.Add : null;
                long lastSent=0;
                await foreach(var frame in _outgoing.Reader.ReadAllAsync(_lifetime.Token))
                {
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                    var outgoingFrame = frame with { Discontinuity = frame.Discontinuity || frame.Sequence != lastSent + 1 };
                    lastSent = frame.Sequence;
                    if (opus is not null)
                    {
                        Task WriteOpus() => opus.Send(_stream, frame, outgoingFrame.Discontinuity, Volatile.Read(ref _targetBitrate),
                            recordOpusPacket, deadline.Token, _datagrams, Volatile.Read(ref _opusLossPercent), reportOpusWrite);
                        if (Bandwidth == null) await WriteOpus();
                        else await Bandwidth.Send(SendPriority.Media, frame.Data.Length, WriteOpus, deadline.Token);
                        continue;
                    }

                    long started = _transportWrites is null ? 0 : Stopwatch.GetTimestamp();
                    bool completed = false;
                    try
                    {
                        Task WritePcm() => AudioProtocol.Write(_stream, outgoingFrame, deadline.Token);
                        if (Bandwidth == null) await WritePcm();
                        else await Bandwidth.Send(SendPriority.Media, frame.Data.Length, WritePcm, deadline.Token);
                        completed = true;
                    }
                    finally
                    {
                        _transportWrites?.Add(frame.Timestamp100Ns, Stopwatch.GetElapsedTime(started), completed);
                    }
                    Interlocked.Increment(ref _packets);Interlocked.Add(ref _payloadBytes, frame.Data.Length);
                    _sent?.Add(frame.Timestamp100Ns, 0, frame.Frames);
                }
            }
            else
            {
                using var opus = _useOpus ? new SystemAudioOpusReceiver() : null;
                while (!_lifetime.IsCancellationRequested)
                {
                    AudioFrame frame;
                    int bytes;
                    if (opus is null)
                    {
                        frame = await AudioProtocol.Read(_stream, _lifetime.Token);
                        bytes = frame.Data.Length;
                    }
                    else
                    {
                        var decoded = await opus.Read(_stream, _lifetime.Token, _datagrams);
                        frame = decoded.Frame;
                        bytes = decoded.Bytes;
                        if (decoded.Fec) Interlocked.Increment(ref _fecFrames);
                        else if (bytes == 0) Interlocked.Increment(ref _plcFrames);
                    }
                    _incoming.Push(frame);
                    Interlocked.Increment(ref _packets);
                    Interlocked.Add(ref _payloadBytes, bytes);
                    if (bytes != 0) _received?.Add(frame.Timestamp100Ns, 0, frame.Frames);
                }
            }
        }
        catch(Exception e)
        {
            if (!_lifetime.IsCancellationRequested &&
                e is IOException or System.Net.Sockets.SocketException or OperationCanceledException)
                TransportInterrupted = true;
            Fail(e);
        }
        finally
        {
            Stop();
            _datagrams?.Retire();
            await Task.WhenAll(standbyWatch, heartbeats);
            _sent?.Flush();
            _transportWrites?.Flush();
            _received?.Flush();
        }
    }

    private async Task WatchDatagramStandby()
    {
        try
        {
            await _stream.ReadExactlyAsync(new byte[1], _lifetime.Token);
            throw new IOException("Unexpected data on the audio datagram standby attachment");
        }
        catch (Exception error) { DatagramInterrupted(error); }
    }

    private async Task SendAudioHeartbeats(OpusAudioDatagrams path)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                await path.SendHeartbeat(deadline.Token);
            }
        }
        catch (Exception error) { DatagramInterrupted(error); }
    }

    private void DatagramInterrupted(Exception error)
    {
        if (_lifetime.IsCancellationRequested) return;
        TransportInterrupted = true;
        Fail(error);
    }

    private void Device()
    {
        byte[]? gainBuffer = null;
        var drift = _sending ? null : new AudioDriftCorrector();
        byte[] scratch = _sending ? [] : new byte[AudioDriftCorrector.ScratchBytes];
        ReadOnlyMemory<byte> playbackSamples = default;
        long lastPosition = 0;
        IAudioEndpoint? endpoint=null;int retries=0,seenFlush=0,silentStreak=0;long sequence=0,lastTimestamp=0;
        AudioFrame? pending=null;int offset=0;long lastCheck=0,seenDiscontinuity=0;bool discontinuity=true,invalidated=false;
        bool highResTimer = timeBeginPeriod(1) == 0;
        try
        {
            _lifetime.Token.ThrowIfCancellationRequested();endpoint=_factory();
            while(!_lifetime.IsCancellationRequested)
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
                            _deviceRestarts=retries;
                            _lifetime.Token.ThrowIfCancellationRequested();if(_lifetime.Token.WaitHandle.WaitOne(100*retries))_lifetime.Token.ThrowIfCancellationRequested();
                            try{endpoint=_factory();}
                            catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult) is 0x88890004 or 0x80070490 or 0x88890010){Log($"audio_device_retry attempt={retries}");}
                        }
                        invalidated=false;discontinuity=true;silentStreak=0;pending=null;drift?.Reset();_incoming.Flush();continue;
                    }
                }
                if(_sending)
                {
                    AudioFrame? frame;
                    try{frame=endpoint.Read();}
                    catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult)==0x88890004){invalidated=true;lastCheck=0;continue;}
                    if(frame is not null)
                    {
                        _captured?.Add(frame.Timestamp100Ns, 0, frame.Frames);
                        _suppressed?.Advance(frame.Timestamp100Ns);
                        if(frame.Timestamp100Ns>=lastTimestamp)
                        {
                            lastTimestamp=frame.Timestamp100Ns;
                            if (SuppressCapture?.Invoke() == true)
                            {
                                discontinuity = true;
                                continue;
                            }
                            if(AudioProtocol.IsSilent(frame.Data))
                            {
                                if(++silentStreak>2)
                                {
                                    Interlocked.Increment(ref _suppressedSilent);
                                    _suppressed?.Add(frame.Timestamp100Ns, 0, frame.Frames);
                                    discontinuity=true;
                                    continue;
                                }
                            }
                            else silentStreak=0;
                            _outgoing.Writer.TryWrite(frame with{Sequence=++sequence,Discontinuity=discontinuity||frame.Discontinuity});discontinuity=false;
                            _sendQueueDropped?.Advance(frame.Timestamp100Ns);
                        }
                        // Drain the capture backlog before polling again. One
                        // sleep per device packet falls behind small periods.
                        continue;
                    }
                }
                else
                {
                    long boundary=_incoming.DiscontinuitySequence;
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
                    int requestedFlush=Volatile.Read(ref _flush);
                    if(seenFlush!=requestedFlush)
                    {
                        seenFlush=requestedFlush;_incoming.Flush();pending=null;drift!.Reset();
                        try{endpoint.Flush();}catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult)==0x88890004){invalidated=true;lastCheck=0;continue;}
                    }
                    if(Volatile.Read(ref _muted)!=0){_incoming.Flush();pending=null;}
                    else
                    {
                        if (pending is null && _incoming.TryTake(out pending))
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
                            var timing = _synchronizeVideo
                                ? _clock.Decide(pending.Timestamp100Ns + (long)offset / AudioProtocol.FrameBytes * 10_000_000 / AudioProtocol.Rate,
                                    (long)(now * (10_000_000d / Stopwatch.Frequency)), out skew)
                                : AudioTiming.Play;
                            if(timing==AudioTiming.Drop)
                            {
                                Interlocked.Increment(ref _lateDrops);
                                _late?.Add(pending.Timestamp100Ns, offset / AudioProtocol.FrameBytes,
                                    (playbackSamples.Length - offset) / AudioProtocol.FrameBytes);
                                pending=null;
                                continue;
                            }
                            if(timing==AudioTiming.Wait){if(_lifetime.Token.WaitHandle.WaitOne(5))break;continue;}
                            _late?.Advance(pending.Timestamp100Ns);
                            ReadOnlySpan<byte> samples = playbackSamples.Span.Slice(offset, Math.Min(playbackSamples.Length - offset,
                                AudioProtocol.MaximumFrames * AudioProtocol.FrameBytes));
                            double gain = Volatile.Read(ref _volume);
                            if (!AudioProtocol.IsUnityGain(gain))
                            {
                                gainBuffer ??= new byte[AudioProtocol.MaximumFrames * AudioProtocol.FrameBytes];
                                Span<byte> output = gainBuffer.AsSpan(0, samples.Length);
                                AudioProtocol.ApplyGain(samples, output, gain, muted: false);
                                samples = output;
                            }
                            int written;
                            try{written=endpoint.Write(samples);}catch(System.Runtime.InteropServices.COMException e)when(unchecked((uint)e.HResult)==0x88890004){invalidated=true;lastCheck=0;continue;}
                            if(written<0||written>samples.Length||written%4!=0)throw new IOException("Invalid audio render progress");
                            if (written > 0 && offset == 0 && endpoint is WindowsAudio outputDevice)
                                PlaybackMeasured?.Invoke(pending.Timestamp100Ns, outputDevice.OutputQueueMs);
                            _written?.Add(pending.Timestamp100Ns, offset / AudioProtocol.FrameBytes,
                                written / AudioProtocol.FrameBytes);
                            offset+=written;if(offset==playbackSamples.Length)pending=null;
                            // Refill available WASAPI capacity immediately, even
                            // across packet/partial-write boundaries. A 5ms wait
                            // can last a full Windows timer tick (~15.6ms), slower
                            // than the 10ms packets supplied by many endpoints.
                            if (written > 0)
                            {
                                if (double.IsFinite(skew)) _estimatedSkewMeasured?.Invoke(Math.Abs(skew));
                                continue;
                            }
                        }
                    }
                }
                if(_lifetime.Token.WaitHandle.WaitOne(_sending ? 2 : 5))break;
            }
        }
        catch(Exception e){Fail(e);}
        finally
        {
            if (highResTimer) _ = timeEndPeriod(1);
            _captured?.Flush();_suppressed?.Flush();_sendQueueDropped?.Flush();_written?.Flush();_late?.Flush();
            try{endpoint?.Dispose();}catch(Exception e){Fail(e);}
            _outgoing.Writer.TryComplete();_incoming.Flush();_deviceDone.TrySetResult();
        }
    }

    private async Task Join(){await Task.WhenAll(_transport,_deviceDone.Task);Log($"audio_session role={(_sending?"capture":"playback")} packets={Packets} codec={(_useOpus?"opus":"pcm")} transport={(_datagrams is null ? "reliable" : "quic-datagram")} application_payload_bytes={PayloadBytes} plc={PlcFrames} fec={FecFrames} suppressed_silent_frames={SuppressedSilentFrames} send_queue_depth={_outgoing.Reader.Count} device_retries={_deviceRestarts} late_drops={_lateDrops} buffered_frames={_incoming.BufferedFrames}");}
    public async ValueTask DisposeAsync(){if(Interlocked.Exchange(ref _disposed,1)!=0){await Completion;return;}Stop();await Completion;_lifetime.Dispose();}

    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
