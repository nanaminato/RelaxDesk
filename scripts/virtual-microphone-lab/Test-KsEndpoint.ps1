param([Parameter(Mandatory)][string]$InstanceId)
$ErrorActionPreference = 'Stop'
if (!('RelaxDeskKsEndpointDiagnostic' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class RelaxDeskKsEndpointDiagnostic
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize,
        [Out] byte[] output, int outputSize, out int written, IntPtr overlapped);

    [DllImport("ksuser.dll", ExactSpelling = true)]
    static extern uint KsCreatePin(SafeFileHandle filter, byte[] connection, uint access, out SafeFileHandle pin);

    static byte[] Query(SafeFileHandle handle, int pin, int id, string name, byte[] tail = null,
        string propertySet = "8C134960-51AD-11CF-878A-94F801C10000")
    {
        bool filter = pin < 0;
        int header = filter ? 24 : 32;
        byte[] request = new byte[header + (tail == null ? 0 : tail.Length)];
        new Guid(propertySet).ToByteArray().CopyTo(request, 0);
        BitConverter.GetBytes(id).CopyTo(request, 16);
        BitConverter.GetBytes(1).CopyTo(request, 20);
        if (!filter) BitConverter.GetBytes(pin).CopyTo(request, 24);
        if (tail != null) tail.CopyTo(request, header);
        byte[] result = new byte[8192];
        int written;
        bool ok = DeviceIoControl(handle, 0x002F0003, request, request.Length, result,
            result.Length, out written, IntPtr.Zero);
        int error = ok ? 0 : Marshal.GetLastWin32Error();
            if (!ok || written < 0 || written > result.Length)
        {
            Console.WriteLine("pin={0} {1} error={2} (0x{2:X8})", pin, name, error);
            return null;
        }
        Array.Resize(ref result, written);
        return result;
    }

    static int Number(SafeFileHandle handle, int pin, int id, string name)
    {
        byte[] data = Query(handle, pin, id, name);
        if (data == null || data.Length < 4) return -1;
        int number = BitConverter.ToInt32(data, 0);
        Console.WriteLine("pin={0} {1}={2}", pin, name, number);
        return number;
    }

    static byte[] DescribeFormat(SafeFileHandle handle, int pin, int id, string label, byte[] input)
    {
        byte[] format = Query(handle, pin, id, label, input);
        if (format != null && format.Length >= 82)
            Console.WriteLine("pin={0} {1}: bytes={2} tag=0x{3:X4} channels={4} Hz={5} bits={6}", pin,
                label, format.Length, BitConverter.ToUInt16(format, 64), BitConverter.ToUInt16(format, 66),
                BitConverter.ToUInt32(format, 68), BitConverter.ToUInt16(format, 78));
        else if (format != null)
            Console.WriteLine("pin={0} {1}: short response ({2} bytes)", pin, label, format.Length);
        return format;
    }

    static void InspectCaptureFormats(SafeFileHandle handle, int pin, byte[] ranges)
    {
        byte[] preferred = null;
        foreach (var mode in new[] { "C18E2F7E-933D-4965-B7D1-1EEF228D2AF3", "9E90EA20-B493-4FD1-A1A8-7E1361A956CF" })
        {
            byte[] list = Query(handle, pin, 16, "ModeDataFormats " + mode, new Guid(mode).ToByteArray());
            if (list == null || list.Length < 16 || BitConverter.ToUInt32(list, 0) != list.Length ||
                BitConverter.ToUInt32(list, 4) != 1 || BitConverter.ToUInt64(list, 8) != 16 ||
                list.Length < 120 || BitConverter.ToUInt32(list, 16) != 104 ||
                BitConverter.ToUInt32(list, 84) != 48000 || BitConverter.ToUInt16(list, 82) != 1 ||
                BitConverter.ToUInt16(list, 94) != 16)
                throw new InvalidOperationException("Unexpected mode format list for " + mode);
            Console.WriteLine("ModeDataFormats {0}: PASS 48000 Hz mono PCM16", mode);
            byte[] attribute = new byte[48];
            BitConverter.GetBytes(48).CopyTo(attribute, 0);
            BitConverter.GetBytes(1).CopyTo(attribute, 4);
            BitConverter.GetBytes(40).CopyTo(attribute, 8);
            new Guid("E1F89EB5-5F46-419B-967B-FF6770B98401").ToByteArray().CopyTo(attribute, 16);
            new Guid(mode).ToByteArray().CopyTo(attribute, 32);
            byte[] proposed = DescribeFormat(handle, pin, 15, "ProposeDataFormat2 " + mode, attribute);
            if (preferred == null) preferred = proposed;
        }
        if (ranges == null || ranges.Length < 12) return;
        int rangeSize = BitConverter.ToInt32(ranges, 8);
        if (rangeSize < 64 || rangeSize > ranges.Length - 8) return;
        byte[] requested = new byte[8 + rangeSize];
        BitConverter.GetBytes(requested.Length).CopyTo(requested, 0);
        BitConverter.GetBytes(1).CopyTo(requested, 4);
        Buffer.BlockCopy(ranges, 8, requested, 8, rangeSize);
        Array.Clear(requested, 12, 4); // Request the advertised range without an attribute list.
        byte[] format = DescribeFormat(handle, pin, 4, "DataIntersection", requested);
        InspectPinOpen(handle, pin, format, "intersection");
        InspectPinOpen(handle, pin, preferred, "default-mode");
    }

    static void InspectPinOpen(SafeFileHandle handle, int pin, byte[] format, string label)
    {
        if (format == null || format.Length < 82) return;
        byte[] interfaces = Query(handle, pin, 5, "Interfaces");
        byte[] mediums = Query(handle, pin, 6, "Mediums");
        if (interfaces == null || interfaces.Length < 32 || mediums == null || mediums.Length < 32) return;
        int count = Math.Min(BitConverter.ToInt32(interfaces, 4), (interfaces.Length - 8) / 24);
        for (int i = 0; i < count && i < 8; i++)
        {
            int offset = 8 + i * 24;
            byte[] connection = new byte[72 + format.Length]; // x64 KSPIN_CONNECT + KSDATAFORMAT
            Buffer.BlockCopy(interfaces, offset, connection, 0, 24);
            new Guid("4747B320-62CE-11CF-A5D6-28DB04C10000").ToByteArray().CopyTo(connection, 24); // Standard DEVIO medium
            BitConverter.GetBytes(pin).CopyTo(connection, 48);
            BitConverter.GetBytes(0x40000000).CopyTo(connection, 64); // KSPRIORITY_NORMAL
            BitConverter.GetBytes(1).CopyTo(connection, 68); // SDK probe priority subclass
            format.CopyTo(connection, 72);
            foreach (uint access in new uint[] { 0x80000000, 0xC0000000 })
            {
                SafeFileHandle stream;
                uint code = KsCreatePin(handle, connection, access, out stream);
                if (stream != null) stream.Dispose();
                Console.WriteLine("pin={0} KsCreatePin format={1} interface={2} medium={3} access=0x{4:X8} code={5} (0x{5:X8})",
                    pin, label, BitConverter.ToInt32(interfaces, offset + 16), BitConverter.ToInt32(mediums, 24), access, code);
            }
        }
    }

    static void InspectConnections(SafeFileHandle handle, string path)
    {
        byte[] connections = Query(handle, -1, 2, "TopologyConnections", null,
            "720D4AC0-7533-11D0-A5D6-28DB04C10000");
        if (connections != null && connections.Length >= 8)
        {
            int count = BitConverter.ToInt32(connections, 4);
            Console.WriteLine("TopologyConnections={0}", count);
            for (int i = 0, offset = 8; i < count && offset <= connections.Length - 16; i++, offset += 16)
            {
                Console.WriteLine("  node={0} pin={1} -> node={2} pin={3}",
                    BitConverter.ToInt32(connections, offset), BitConverter.ToInt32(connections, offset + 4),
                    BitConverter.ToInt32(connections, offset + 8), BitConverter.ToInt32(connections, offset + 12));
            }
        }
        if (path.EndsWith(@"\Topology", StringComparison.OrdinalIgnoreCase))
        {
            // KSP_PIN includes both PinId and Reserved after KSPROPERTY.
            byte[] jack = Query(handle, 0, 1, "JackDescription", null,
                "4509F757-2D46-4637-8E62-CE7DB944F57B");
            if (jack != null && jack.Length >= 36)
                Console.WriteLine("JackDescription: count={0} connected={1}", BitConverter.ToInt32(jack, 4),
                    BitConverter.ToInt32(jack, 32) != 0);
        }
    }

    static void InspectLabStreamCounts(SafeFileHandle handle, string stage)
    {
        byte[] counts = Query(handle, -1, 0, "LabNewStreamCounts", null,
            "22E48D9A-C72F-45A0-B5AF-B2DE4F86E28D");
        if (counts != null && counts.Length == 24)
            Console.WriteLine("NewStream {0} entered={1} badArguments={2} badFormat={3} busy={4} allocationFailed={5} opened={6}",
                stage, BitConverter.ToInt32(counts, 0), BitConverter.ToInt32(counts, 4),
                BitConverter.ToInt32(counts, 8), BitConverter.ToInt32(counts, 12),
                BitConverter.ToInt32(counts, 16), BitConverter.ToInt32(counts, 20));
    }

    public static void Inspect(string path)
    {
        Console.WriteLine(path);
        using (var handle = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                Console.WriteLine("Open failed: {0} (0x{0:X8})", error);
                return;
            }
            InspectConnections(handle, path);
            int count = Number(handle, -1, 1, "Count");
            for (int pin = 0; pin < count && pin < 16; pin++)
            {
                Number(handle, pin, 2, "Dataflow");
                Number(handle, pin, 7, "Communication");
                byte[] category = Query(handle, pin, 11, "Category");
                if (category != null && category.Length == 16)
                    Console.WriteLine("pin={0} Category={1}", pin, new Guid(category));
                byte[] ranges = Query(handle, pin, 3, "DataRanges");
                if (ranges != null && ranges.Length >= 8)
                    Console.WriteLine("pin={0} DataRanges={1} bytes={2}", pin, BitConverter.ToInt32(ranges, 4), ranges.Length);
                if (path.EndsWith(@"\Wave", StringComparison.OrdinalIgnoreCase) && pin == 1)
                {
                    InspectLabStreamCounts(handle, "before");
                    InspectCaptureFormats(handle, pin, ranges);
                    InspectLabStreamCounts(handle, "after");
                }
                byte[] physical = Query(handle, pin, 10, "PhysicalConnection");
                if (physical != null && physical.Length >= 10)
                    Console.WriteLine("pin={0} PhysicalConnection={1} pin={2}", pin,
                        Encoding.Unicode.GetString(physical, 8, physical.Length - 8).TrimEnd('\0'), BitConverter.ToInt32(physical, 4));
            }
        }
    }
}
'@
}

$base = '\\?\' + $InstanceId.Replace('\','#') + '#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\'
[RelaxDeskKsEndpointDiagnostic]::Inspect($base + 'Topology')
[RelaxDeskKsEndpointDiagnostic]::Inspect($base + 'Wave')

