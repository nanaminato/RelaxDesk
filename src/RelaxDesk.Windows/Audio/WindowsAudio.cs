using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RelaxDesk.Core.Audio;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Audio;

// Apartment-owned WASAPI shared streams. Create/use/dispose on one dedicated STA.
// Host authorization and transport belong to the caller; construction opens a device.
public sealed partial class WindowsAudio:IAudioEndpoint
{
    private const long SharedMicrophoneBuffer100Ns = 2_500_000;
    private readonly int _owner=Environment.CurrentManagedThreadId;
    private readonly bool _capture, _microphone;
    private readonly bool _exclusive;
    private readonly string? _selectedDevice;
    private int SampleBytes => _microphone ? 2 : AudioProtocol.FrameBytes;
    private object? _enumeratorObject,_clientObject,_service;
    private IAudioClock? _renderClock;
    private ulong _renderFrequency;
    private IMMDevice? _device;
    private IAudioClient? _client;
    private uint _capacity;
    private bool _started,_disposed;
    private SafeWaitHandle? _captureEvent;
    private nint _audioScheduling;
    private long _sequence;
    private bool _microphoneTimestampFallback;
    public string DeviceId{get;private set;}="";
    internal uint CaptureBufferFrames => _capacity;
    internal bool HasAudioScheduling => _audioScheduling != 0;
    public WindowsAudio(bool capture) : this(capture, microphone: false, null) { }

    private WindowsAudio(bool capture, bool microphone, string? deviceId, EventWaitHandle? captureReady = null,
        bool raw = false, bool exclusive = false)
    {
        if(Thread.CurrentThread.GetApartmentState()!=ApartmentState.STA)throw new InvalidOperationException("Audio requires an owned STA thread");
        WindowsSessionAccess.EnsureAllowed();_capture=capture;
        _microphone=microphone;_exclusive=exclusive;_selectedDevice=deviceId;
        try
        {
            _enumeratorObject=CreateEnumerator();
            var enumerator=(IMMDeviceEnumerator)_enumeratorObject;
            if (deviceId is null) Check(enumerator.GetDefaultAudioEndpoint(microphone ? 1 : 0, microphone ? 2 : 0, out _device));
            else Check(enumerator.GetDevice(deviceId, out _device));
            Check(_device.GetId(out string id));DeviceId=id;
            var iid=typeof(IAudioClient).GUID;Check(_device.Activate(ref iid,23,0,out _clientObject), "IMMDevice.Activate(IAudioClient)");_client=(IAudioClient)_clientObject;
            if (raw)
            {
                var properties = new AudioClientProperties { Size = (uint)Marshal.SizeOf<AudioClientProperties>(), Options = 1 };
                Check(((IAudioClient2)_clientObject).SetClientProperties(in properties));
            }
            var format=new WaveFormat{Tag=1,Channels=(ushort)(SampleBytes/2),Rate=48000,
                AverageBytes=(uint)(48000*SampleBytes),Align=(ushort)SampleBytes,Bits=16};
            // Engine conversion applies to shared streams. Exclusive mode is used only by the verifier.
            uint flags = exclusive ? 0 : 0x88000000u | (capture && !microphone ? 0x00020000u : 0);
            if (captureReady is not null) flags |= 0x00040000u; // AUDCLNT_STREAMFLAGS_EVENTCALLBACK
            bool scheduledMicrophone = microphone && captureReady is not null && !exclusive;
            // Keep loopback capture buffer compact (40 ms) while allowing
            // microphone and render streams to absorb short scheduling stalls.
            long duration = scheduledMicrophone ? SharedMicrophoneBuffer100Ns : (capture && !microphone ? 400_000 : 1_000_000);
            long period = 0;
            if (exclusive)
            {
                Check(_client.GetDevicePeriod(out period, out _), "IAudioClient.GetDevicePeriod");
                duration = period;
            }
            int initialized = _client.Initialize(exclusive ? 1 : 0, flags, duration, period, ref format, 0);
            const int bufferSizeNotAligned = unchecked((int)0x88890019);
            if (exclusive && initialized == bufferSizeNotAligned)
            {
                Check(_client.GetBufferSize(out uint alignedFrames));
                if (alignedFrames is 0 or > AudioProtocol.MaximumFrames)
                    throw new IOException("Exclusive microphone buffer exceeds the supported packet size");
                long alignedPeriod = (alignedFrames * 10_000_000L + format.Rate / 2) / format.Rate;
                Marshal.ReleaseComObject(_clientObject);
                _clientObject = null;
                _client = null;
                Check(_device.Activate(ref iid, 23, 0, out _clientObject));
                _client = (IAudioClient)_clientObject;
                initialized = _client.Initialize(1, flags, alignedPeriod, alignedPeriod, ref format, 0);
            }
            Check(initialized, "IAudioClient.Initialize");
            if (captureReady is not null)
            {
                var handle = captureReady.SafeWaitHandle;
                bool retained = false;
                handle.DangerousAddRef(ref retained);
                _captureEvent = handle;
                Check(_client.SetEventHandle(handle.DangerousGetHandle()));
            }
            Check(_client.GetBufferSize(out _capacity));
            if (_capacity == 0 || _capacity > (exclusive ? AudioProtocol.MaximumFrames : AudioProtocol.Rate))
                throw new IOException("Unbounded audio endpoint buffer");
            iid=capture?typeof(IAudioCaptureClient).GUID:typeof(IAudioRenderClient).GUID;Check(_client.GetService(ref iid,out _service));
            if (!capture)
            {
                iid = typeof(IAudioClock).GUID;
                if (_client.GetService(ref iid, out object clock) >= 0)
                {
                    _renderClock = (IAudioClock)clock;
                    _ = _renderClock.GetFrequency(out _renderFrequency);
                }
            }
            if (scheduledMicrophone || !exclusive)
            {
                uint taskIndex = 0;
                _audioScheduling = AvSetMmThreadCharacteristics("Audio", ref taskIndex);
            }
            Check(_client.Start());_started=true;
        }
        catch{Dispose();throw;}
    }

    private void Guard(bool checkDesktop = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owner != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Audio apartment changed");
        if (checkDesktop) WindowsSessionAccess.EnsureAllowed();
    }

    private static void Check(int result){Marshal.ThrowExceptionForHR(result);}

    private static void Check(int result, string operation)
    {
        if (result < 0 && Marshal.GetExceptionForHR(result) is { } error)
        {
            error.Data["WasapiOperation"] = operation;
            throw error;
        }
    }
    public bool IsDefaultDevice()
    {
        Guard();
        if (_selectedDevice is not null)
        {
            Check(_device!.GetState(out uint state));
            return state == 1;
        }
        var enumerator=(IMMDeviceEnumerator)_enumeratorObject!;
        Check(enumerator.GetDefaultAudioEndpoint(_microphone ? 1 : 0, _microphone ? 2 : 0, out var current));
        try{Check(current.GetId(out string id));return id==DeviceId;}finally{Marshal.ReleaseComObject(current);}
    }
    public AudioFrame? Read()
    {
        if (_microphone) throw new InvalidOperationException("Use ReadMicrophone for mono capture");
        var packet = ReadCapture<byte>(AudioProtocol.FrameBytes);
        return packet is { } value ? new(++_sequence, value.Timestamp100ns, value.Discontinuity || _sequence == 1, value.Samples) : null;
    }

    private unsafe (long Timestamp100ns, bool Discontinuity, T[] Samples)? ReadCapture<T>(int elementsPerFrame,
        Action<MicrophonePacketTiming>? observe = null) where T : unmanaged
    {
        long readStarted = observe is null ? 0 : Stopwatch.GetTimestamp();
        Guard(checkDesktop: false);
        if (!_capture) throw new InvalidOperationException("Not a capture stream");
        var source = (IAudioCaptureClient)_service!;
        if (!_exclusive)
        {
            Check(source.GetNextPacketSize(out uint next));
            if (next == 0) return null;
        }
        // An empty packet poll does not read audio. Check the desktop just
        // before obtaining samples from the endpoint.
        try { WindowsSessionAccess.EnsureAllowed(); }
        catch (WindowsSessionUnavailableException error) when (!_microphone &&
            error.Reason is ("input-desktop-unavailable" or "input-desktop-unsupported"))
        { return null; }
        int result = source.GetBuffer(out nint data, out uint frames, out uint flags, out ulong position, out ulong clock);
        long bufferReturned = observe is null ? 0 : Stopwatch.GetTimestamp();
        if ((result > 0 && frames == 0) || (_exclusive && result == unchecked((int)0x88890018))) return null;
        Check(result);
        if (frames == 0) throw new IOException("WASAPI returned an empty packet without an empty status");
        try
        {
            uint maximumFrames = _microphone && !_exclusive ? _capacity : AudioProtocol.MaximumFrames;
            if (frames > maximumFrames) throw new IOException("Audio capture packet exceeds the supported size");
            var samples = new T[checked((int)frames * elementsPerFrame)];
            if ((flags & 2) == 0)
            {
                if (data == 0) throw new IOException("Audio sample missing");
                new ReadOnlySpan<T>((void*)data, samples.Length).CopyTo(samples);
            }
            // WASAPI QPC position is already converted to 100ns, like media timestamps.
            bool timestampValid = (flags & 4) == 0 && clock <= long.MaxValue && (!_microphone || clock != 0);
            long timestamp = timestampValid ? (long)clock :
                checked((long)(Stopwatch.GetTimestamp() * (10_000_000d / Stopwatch.Frequency)));
            if (_microphone && !timestampValid)
            {
                // WASAPI timestamps refer to the first sample, before this read completed.
                long packetDuration = (long)frames * 10_000_000 / MicrophoneProtocol.SampleRate;
                timestamp = Math.Max(0, timestamp - packetDuration);
            }
            bool discontinuity = (flags & 1) != 0;
            if (_microphone)
                discontinuity = MicrophoneTimestampBoundary(discontinuity, !timestampValid, ref _microphoneTimestampFallback);
            return (timestamp, discontinuity, samples);
        }
        finally
        {
            Check(source.ReleaseBuffer(frames));
            observe?.Invoke(new(readStarted, bufferReturned, Stopwatch.GetTimestamp(), position, clock, frames, flags));
        }
    }

    internal static bool MicrophoneTimestampBoundary(bool deviceDiscontinuity, bool fallback, ref bool previousFallback)
    {
        bool changed = previousFallback != fallback;
        previousFallback = fallback;
        return deviceDiscontinuity || changed;
    }
    public (double Frames, long Timestamp100ns)? ReadPlaybackPosition()
    {
        if (_renderClock is null || _renderFrequency == 0 || _renderClock.GetPosition(out ulong position, out ulong timestamp) != 0)
            return null;
        return (position * (double)AudioProtocol.Rate / _renderFrequency, (long)timestamp);
    }

    public double OutputQueueMs { get; private set; }
    public Action<double>? PlaybackQueueMeasured { get; init; }

    public unsafe int Write(ReadOnlySpan<byte> samples)
    {
        Guard();if(_capture||samples.Length%AudioProtocol.FrameBytes!=0||samples.Length>AudioProtocol.MaximumFrames*AudioProtocol.FrameBytes)throw new ArgumentException("Invalid render data");
        Check(_client!.GetCurrentPadding(out uint padding));if(padding>_capacity)throw new IOException("Audio padding exceeds capacity");
        uint targetPadding=Math.Min(_capacity,(uint)(AudioProtocol.Rate/25));
        uint frames=Math.Min(padding>=targetPadding?0:targetPadding-padding,(uint)(samples.Length/AudioProtocol.FrameBytes));if(frames==0)return 0;
        var sink=(IAudioRenderClient)_service!;Check(sink.GetBuffer(frames,out nint target));
        bool copied=false;
        int bytes = checked((int)frames * AudioProtocol.FrameBytes);
        try
        {
            if (target == 0) throw new IOException("Audio render buffer is null");
            samples[..bytes].CopyTo(new Span<byte>((void*)target, bytes));
            copied = true;
        }
        finally{Check(sink.ReleaseBuffer(frames,copied?0u:2u));}
        OutputQueueMs = padding * 1000d / AudioProtocol.Rate;
        PlaybackQueueMeasured?.Invoke(OutputQueueMs);
        return bytes;
    }
    public void Flush(){Guard();if(_capture)throw new InvalidOperationException("Only playback can flush");Check(_client!.Stop());Check(_client.Reset());Check(_client.Start());}
    public void Dispose()
    {
        if(_disposed)return;if(_owner!=Environment.CurrentManagedThreadId)throw new InvalidOperationException("Dispose audio on owner apartment");_disposed=true;
        try{if(_started)_client!.Stop();}
        finally
        {
            try
            {
                if (_renderClock is not null) Marshal.ReleaseComObject(_renderClock);
                if (_service is not null) Marshal.ReleaseComObject(_service);
                if (_clientObject is not null) Marshal.ReleaseComObject(_clientObject);
                if (_device is not null) Marshal.ReleaseComObject(_device);
                if (_enumeratorObject is not null) Marshal.ReleaseComObject(_enumeratorObject);
            }
            finally
            {
                _service = _clientObject = _enumeratorObject = null;
                _client = null;
                _device = null;
                _captureEvent?.DangerousRelease();
                _captureEvent = null;
                if (_audioScheduling != 0)
                {
                    AvRevertMmThreadCharacteristics(_audioScheduling);
                    _audioScheduling = 0;
                }
            }
        }
    }
    [DllImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint AvSetMmThreadCharacteristics(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);

    [ComImport, Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClock
    {
        [PreserveSig] int GetFrequency(out ulong frequency);
        [PreserveSig] int GetPosition(out ulong position, out ulong qpcPosition);
    }

    [StructLayout(LayoutKind.Sequential,Pack=2)]
    private struct WaveFormat{public ushort Tag,Channels;public uint Rate,AverageBytes;public ushort Align,Bits,Extra;}
    [ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]int EnumAudioEndpoints(int flow,uint mask,out IMMDeviceCollection collection);
        [PreserveSig]int GetDefaultAudioEndpoint(int flow,int role,out IMMDevice endpoint);
        [PreserveSig]int GetDevice([MarshalAs(UnmanagedType.LPWStr)]string id,out IMMDevice endpoint);
        [PreserveSig]int RegisterEndpointNotificationCallback(nint callback);
        [PreserveSig]int UnregisterEndpointNotificationCallback(nint callback);
    }
    [ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]int Activate(ref Guid iid,uint context,nint parameters,[MarshalAs(UnmanagedType.IUnknown)]out object instance);
        [PreserveSig]int OpenPropertyStore(uint access,out IPropertyStore store);
        [PreserveSig]int GetId([MarshalAs(UnmanagedType.LPWStr)]out string id);
        [PreserveSig]int GetState(out uint state);
    }
    [ComImport,Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]int Initialize(int mode,uint flags,long duration,long periodicity,ref WaveFormat format,nint session);
        [PreserveSig]int GetBufferSize(out uint frames);
        [PreserveSig]int GetStreamLatency(out long latency);
        [PreserveSig]int GetCurrentPadding(out uint frames);
        [PreserveSig]int IsFormatSupported(int mode,nint format,out nint closest);
        [PreserveSig]int GetMixFormat(out nint format);
        [PreserveSig]int GetDevicePeriod(out long normal,out long minimum);
        [PreserveSig]int Start();[PreserveSig]int Stop();[PreserveSig]int Reset();
        [PreserveSig]int SetEventHandle(nint handle);
        [PreserveSig]int GetService(ref Guid iid,[MarshalAs(UnmanagedType.IUnknown)]out object instance);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProperties { public uint Size; public int IsOffload, Category; public uint Options; }

    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient2
    {
        // IAudioClient vtable precedes the IAudioClient2 methods.
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long periodicity, ref WaveFormat format, nint session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int mode, nint format, out nint closest);
        [PreserveSig] int GetMixFormat(out nint format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int IsOffloadCapable(int category, out int capable);
        [PreserveSig] int SetClientProperties(in AudioClientProperties properties);
    }

    [ComImport,Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]int GetBuffer(out nint data,out uint frames,out uint flags,out ulong position,out ulong clock);
        [PreserveSig]int ReleaseBuffer(uint frames);
        [PreserveSig]int GetNextPacketSize(out uint frames);
    }
    [ComImport,Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig]int GetBuffer(uint frames,out nint data);
        [PreserveSig]int ReleaseBuffer(uint frames,uint flags);
    }
}
