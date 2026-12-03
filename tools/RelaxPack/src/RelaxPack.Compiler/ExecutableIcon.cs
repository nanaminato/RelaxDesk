using System.Buffers.Binary;
using System.ComponentModel;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using RelaxPack.Core;

namespace RelaxPack.Compiler;

internal static class ExecutableIcon
{
    internal static void Embed(string executable, string iconPath)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Writing installer icons requires Windows.");
        using (var input = File.OpenRead(executable))
        using (var pe = new PEReader(input))
        {
            long rawEnd = pe.PEHeaders.SectionHeaders.Max(section => (long)section.PointerToRawData + section.SizeOfRawData);
            if (input.Length > rawEnd)
                throw new InvalidDataException("Use the Native AOT bootstrapper for a custom icon. The executable already contains a file overlay.");
        }
        Paths.NoLinks(iconPath);
        using var icon = File.OpenRead(iconPath);
        if (icon.Length is < 22 or > 8 * 1024 * 1024)
            throw new InvalidDataException("Installer icon must be an ICO file up to 8 MiB.");
        var bytes = new byte[(int)icon.Length];
        icon.ReadExactly(bytes);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4));
        int tableEnd = 6 + 16 * count;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x00010000 || count is 0 or > 256 || tableEnd > bytes.Length)
            throw new InvalidDataException("Invalid ICO directory.");

        var group = new byte[6 + 14 * count];
        bytes.AsSpan(0, 6).CopyTo(group);
        var images = new byte[count][];
        long totalBytes = 0;
        for (int i = 0; i < count; i++)
        {
            var entry = bytes.AsSpan(6 + 16 * i, 16);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (length == 0 || offset < tableEnd || (ulong)offset + length > (ulong)bytes.Length)
                throw new InvalidDataException($"Invalid ICO image bounds at index {i}.");
            totalBytes += length;
            if (totalBytes > 8 * 1024 * 1024)
                throw new InvalidDataException("Combined icon images exceed 8 MiB.");
            images[i] = bytes.AsSpan((int)offset, (int)length).ToArray();
            entry[..12].CopyTo(group.AsSpan(6 + 14 * i));
            BinaryPrimitives.WriteUInt16LittleEndian(group.AsSpan(18 + 14 * i), ImageId(i));
        }

        nint update = BeginUpdateResource(executable, false);
        if (update == 0)
            throw ResourceError();
        try
        {
            for (int i = 0; i < count; i++)
                if (!UpdateResource(update, 3, ImageId(i), 0, images[i], (uint)images[i].Length))
                    throw ResourceError();
            if (!UpdateResource(update, 14, Bundle.InstallerIconResourceId, 0, group, (uint)group.Length))
                throw ResourceError();
        }
        catch
        {
            EndUpdateResource(update, true);
            throw;
        }
        if (!EndUpdateResource(update, false))
            throw ResourceError();
    }

    private static ushort ImageId(int index) => (ushort)(0x7000 + index);

    private static IOException ResourceError() =>
        new("Could not write the installer icon resource.", new Win32Exception(Marshal.GetLastWin32Error()));

    [DllImport("kernel32.dll", EntryPoint = "BeginUpdateResourceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint BeginUpdateResource(string fileName, [MarshalAs(UnmanagedType.Bool)] bool deleteExisting);

    [DllImport("kernel32.dll", EntryPoint = "UpdateResourceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateResource(nint handle, nint type, nint name, ushort language, byte[] data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "EndUpdateResourceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndUpdateResource(nint handle, [MarshalAs(UnmanagedType.Bool)] bool discard);
}
