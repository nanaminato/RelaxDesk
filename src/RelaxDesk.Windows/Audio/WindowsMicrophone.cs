using System.Runtime.InteropServices;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public sealed record MicrophoneDevice(string Id, string Name);
public sealed record MicrophoneCapture(long Timestamp100ns, bool Discontinuity, short[] Samples);

public sealed partial class WindowsAudio
{
    static object CreateEnumerator() =>
        Activator.CreateInstance(Type.GetTypeFromCLSID(new("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;

    // A null identifier follows the system default communications capture
    // endpoint. No default endpoint or global volume is modified.
    public static WindowsAudio OpenMicrophone(string? deviceId = null) =>
        new(capture: true, microphone: true, deviceId);

    public MicrophoneCapture? ReadMicrophone()
    {
        if (!microphone) throw new InvalidOperationException("Not a microphone capture stream");
        return ReadCapture() is { } value
            ? new(value.Timestamp100ns, value.Discontinuity, MemoryMarshal.Cast<byte, short>(value.Bytes).ToArray())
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

    static string? FriendlyName(IMMDevice endpoint)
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
    struct PropertyKey { public Guid Category; public uint Property; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Value;
    }

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropertyValue value);

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropertyValue value);
    }
}
