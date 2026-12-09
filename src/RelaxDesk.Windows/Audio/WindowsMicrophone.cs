using System.Runtime.InteropServices;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Audio;

public sealed record MicrophoneDevice(string Id, string Name);
public sealed record MicrophoneCapture(long Timestamp100Ns, bool Discontinuity, short[] Samples);
internal readonly record struct MicrophonePacketTiming(long ReadStarted, long BufferReturned, long Released,
    ulong DevicePosition, ulong Clock100Ns, uint Frames, uint Flags);

public sealed partial class WindowsAudio
{
    private static object CreateEnumerator() =>
        Activator.CreateInstance(Type.GetTypeFromCLSID(new("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;

    // A null identifier follows the system default communications capture
    // endpoint. No default endpoint or global volume is modified.
    // The capture endpoint retains the optional native event until disposal.
    public static WindowsAudio OpenMicrophone(string? deviceId = null, EventWaitHandle? captureReady = null) =>
        new(capture: true, microphone: true, deviceId, captureReady);

    internal static WindowsAudio OpenRawMicrophone(string deviceId, EventWaitHandle captureReady) =>
        new(capture: true, microphone: true, deviceId, captureReady, raw: true);

    internal static WindowsAudio OpenExclusiveMicrophone(string deviceId, EventWaitHandle captureReady) =>
        new(capture: true, microphone: true, deviceId, captureReady, exclusive: true);

    internal static (uint Rate, ushort Channels, ushort Bits, ushort Tag) ReadMicrophoneMixFormat(string deviceId, Action<string>? report = null)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Audio requires an STA thread");
        WindowsSessionAccess.EnsureAllowed();
        var owner = CreateEnumerator();
        try
        {
            Check(((IMMDeviceEnumerator)owner).GetDevice(deviceId, out var endpoint));
            try
            {
                if (report is not null) ReportStoredFormats(endpoint, report);
                var iid = typeof(IAudioClient).GUID;
                Check(endpoint.Activate(ref iid, 23, 0, out var audioClient), "IMMDevice.Activate(IAudioClient)");
                try
                {
                    Check(((IAudioClient)audioClient).GetMixFormat(out nint format), "IAudioClient.GetMixFormat");
                    try
                    {
                        if (format == 0) throw new IOException("WASAPI did not return an endpoint mix format");
                        var value = Marshal.PtrToStructure<WaveFormat>(format);
                        return (value.Rate, value.Channels, value.Bits, value.Tag);
                    }
                    finally { Marshal.FreeCoTaskMem(format); }
                }
                finally { Marshal.ReleaseComObject(audioClient); }
            }
            finally { Marshal.ReleaseComObject(endpoint); }
        }
        finally { Marshal.ReleaseComObject(owner); }
    }

    public MicrophoneCapture? ReadMicrophone() => ReadMicrophone(null);

    internal MicrophoneCapture? ReadMicrophone(Action<MicrophonePacketTiming>? observe)
    {
        if (!_microphone) throw new InvalidOperationException("Not a microphone capture stream");
        return ReadCapture<short>(1, observe) is { } value
            ? new(value.Timestamp100ns, value.Discontinuity, value.Samples)
            : null;
    }

    public static IReadOnlyList<MicrophoneDevice> ListMicrophones()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Audio requires an STA thread");
        WindowsSessionAccess.EnsureAllowed();
        var owner = CreateEnumerator();
        try
        {
            Check(((IMMDeviceEnumerator)owner).EnumAudioEndpoints(1, 1, out var collection));
            try
            {
                Check(collection.GetCount(out uint count));
                var devices = new List<MicrophoneDevice>();
                for (uint index = 0; index < count; index++)
                {
                    Check(collection.Item(index, out var endpoint));
                    try
                    {
                        Check(endpoint.GetId(out var id));
                        devices.Add(new(id, FriendlyName(endpoint) ?? id));
                    }
                    finally { Marshal.ReleaseComObject(endpoint); }
                }
                return devices.AsReadOnly();
            }
            finally { Marshal.ReleaseComObject(collection); }
        }
        finally { Marshal.ReleaseComObject(owner); }
    }

    internal static string?[] ReadDefaultMicrophoneIds()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Audio requires an STA thread");
        WindowsSessionAccess.EnsureAllowed();
        var owner = CreateEnumerator();
        try
        {
            var enumerator = (IMMDeviceEnumerator)owner;
            var defaults = new string?[3];
            for (int role = 0; role < defaults.Length; role++)
            {
                int result = enumerator.GetDefaultAudioEndpoint(1, role, out var device);
                if (result == unchecked((int)0x80070490)) continue; // No endpoint for this role.
                Check(result);
                try { Check(device.GetId(out defaults[role])); }
                finally { Marshal.ReleaseComObject(device); }
            }
            return defaults;
        }
        finally { Marshal.ReleaseComObject(owner); }
    }

    public static Task<IReadOnlyList<MicrophoneDevice>> ListMicrophonesAsync()
    {
        var result = new TaskCompletionSource<IReadOnlyList<MicrophoneDevice>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { result.TrySetResult(ListMicrophones()); }
            catch (Exception error) { result.TrySetException(error); }
        }) { IsBackground = true, Name = "RelaxDesk microphone devices" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return result.Task;
    }

    // Read the public property-store values before GetMixFormat, which can
    // itself fail when the audio engine has not selected a device format.
    private static void ReportStoredFormats(IMMDevice endpoint, Action<string> report)
    {
        int opened = endpoint.OpenPropertyStore(0, out var store);
        if (opened < 0) { report($"OpenPropertyStore HRESULT=0x{opened:X8}"); return; }
        try
        {
            Read("DeviceFormat", new("F19F064D-082C-4E27-BC73-6882A1BB8E4C"), 0);
            Read("OEMFormat", new("E4870E26-3CC5-4CD2-BA46-CA0A9A70ED04"), 3);
        }
        finally { Marshal.ReleaseComObject(store); }

        void Read(string name, Guid category, uint id)
        {
            var key = new PropertyKey { Category = category, Property = id };
            int hr = store.GetValue(ref key, out var value);
            try
            {
                report($"{name} HRESULT=0x{hr:X8} vt={value.Type}");
                if (hr < 0 || value.Type != 65) return; // VT_BLOB
                var blob = value.Blob;
                report($"{name} bytes={blob.Length}");
                if (blob.Data == 0 || blob.Length is < 18 or > 4096) return;
                byte[] bytes = new byte[blob.Length];
                Marshal.Copy(blob.Data, bytes, 0, bytes.Length);
                report($"{name} WAVEFORMATEX={Convert.ToHexString(bytes)}");
            }
            finally { PropVariantClear(ref value); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyBlob { public uint Length; public nint Data; }

    private static string? FriendlyName(IMMDevice endpoint)
    {
        if (endpoint.OpenPropertyStore(0, out var store) < 0) return null;
        try
        {
            var key = new PropertyKey { Category = new("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Property = 14 };
            if (store.GetValue(ref key, out var value) < 0) return null;
            try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Value) : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Category; public uint Property; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Value;
        [FieldOffset(8)] public PropertyBlob Blob;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropertyValue value);

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropertyValue value);
    }
}
