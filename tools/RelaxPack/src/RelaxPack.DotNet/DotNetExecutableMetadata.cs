using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace RelaxPack.DotNet;

internal static class DotNetExecutableMetadata
{
    // Binary-format marker written by the .NET apphost bundler.
    private static readonly byte[] BundleMarker = Convert.FromHexString(
        "8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");

    public static long GetBundleHeaderOffset(PEReader image)
    {
        foreach (var section in image.PEHeaders.SectionHeaders)
        {
            if (section.SizeOfRawData < BundleMarker.Length + sizeof(long) || section.VirtualAddress <= 0)
                continue;
            var block = image.GetSectionData(section.VirtualAddress);
            int length = Math.Min(block.Length, 4 * 1024 * 1024);
            var bytes = block.GetContent(0, length).AsSpan();
            int marker = bytes.IndexOf(BundleMarker);
            if (marker >= sizeof(long))
                return BinaryPrimitives.ReadInt64LittleEndian(bytes[(marker - sizeof(long))..marker]);
        }
        return 0;
    }

    public static byte[] ReadBundleRuntimeConfig(Stream executable, long headerOffset)
    {
        const int minimumHeader = 12 + 1 + 40;
        if (headerOffset <= 0 || headerOffset > executable.Length - minimumHeader)
            throw new InvalidDataException("Invalid .NET single-file bundle header location.");
        executable.Position = headerOffset;
        using var reader = new BinaryReader(executable, System.Text.Encoding.UTF8, leaveOpen: true);
        uint major = reader.ReadUInt32();
        if (major is not (2 or 6) || reader.ReadUInt32() != 0 || reader.ReadInt32() <= 0)
            throw new InvalidDataException("Unsupported .NET single-file bundle header.");
        int idLength;
        try { idLength = reader.Read7BitEncodedInt(); }
        catch (FormatException error) { throw new InvalidDataException("Invalid .NET bundle identifier.", error); }
        if (idLength is <= 0 or > 128 || executable.Position + idLength > executable.Length - 40)
            throw new InvalidDataException("Invalid .NET bundle identifier.");
        // The dependency descriptor is followed by the runtimeconfig descriptor.
        executable.Position += idLength + 16;
        long offset = reader.ReadInt64();
        long size = reader.ReadInt64();
        if (size is <= 0 or > 1024 * 1024 || offset <= 0 || offset > headerOffset - size)
            throw new InvalidDataException("Invalid embedded .NET runtime configuration location.");
        executable.Position = offset;
        var json = new byte[(int)size];
        executable.ReadExactly(json);
        return json;
    }

    public static bool HasNativeAotHeader(PEReader image)
    {
        foreach (var section in image.PEHeaders.SectionHeaders)
        {
            if (section.Name != ".rdata" || section.VirtualAddress <= 0)
                continue;
            var block = image.GetSectionData(section.VirtualAddress);
            var bytes = block.GetContent(0, Math.Min(block.Length, 32 * 1024 * 1024)).AsSpan();
            while (bytes.IndexOf("RTR\0"u8) is int offset && offset >= 0)
            {
                if (IsNativeAotHeader(bytes[offset..], image.PEHeaders.PEHeader!.Magic == PEMagic.PE32Plus ? 16 : 12))
                    return true;
                bytes = bytes[(offset + 4)..];
            }
        }
        return false;
    }

    private static bool IsNativeAotHeader(ReadOnlySpan<byte> header, int entrySize)
    {
        // Native AOT ModuleHeaders.h uses pointer-sized ranges and section IDs starting at 200.
        const int headerSize = 16;
        if (header.Length < headerSize || header[15] != 1 || header[14] != entrySize
            || BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) == 0)
            return false;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]);
        if (count < 2 || count > (header.Length - headerSize) / entrySize)
            return false;

        int previous = 199;
        bool hasTypeManager = false;
        for (int index = 0; index < count; index++)
        {
            int id = BinaryPrimitives.ReadInt32LittleEndian(header[(headerSize + index * entrySize)..]);
            if (id <= previous || id > 399)
                return false;
            hasTypeManager |= id == 204;
            previous = id;
        }
        return hasTypeManager;
    }
}
