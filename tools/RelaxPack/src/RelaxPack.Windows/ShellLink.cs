using System.Runtime.InteropServices;
using RelaxPack.Core;

namespace RelaxPack.Windows;

public static unsafe partial class ShellLink
{
    // IShellLinkW and IPersistFile slots include the three IUnknown methods.
    private const int SetWorkingDirectorySlot = 9;
    private const int SetPathSlot = 20;
    private const int SaveSlot = 6;

    public static void WriteNew(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Shell links require Windows.");
        if (!Path.IsPathFullyQualified(linkPath) || !Path.IsPathFullyQualified(targetPath)
            || !Path.GetExtension(linkPath).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use absolute paths and a .lnk shortcut filename.");
        Paths.NoLinks(linkPath);
        Paths.NoLinks(targetPath);
        using (new FileStream(linkPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        bool saved = false;
        try
        {
            Save(linkPath, targetPath);
            saved = true;
        }
        finally
        {
            if (!saved)
                File.Delete(linkPath);
        }
    }

    private static void Save(string linkPath, string targetPath)
    {
        const int alreadyDifferentApartment = unchecked((int)0x80010106);
        int initialized = CoInitializeEx(0, 0);
        if (initialized != alreadyDifferentApartment)
            ThrowOnFailure(initialized);
        nint link = 0;
        nint persist = 0;
        try
        {
            var clsid = new Guid("00021401-0000-0000-C000-000000000046");
            var iid = new Guid("000214F9-0000-0000-C000-000000000046");
            ThrowOnFailure(CoCreateInstance(in clsid, 0, 1, in iid, out link));
            nint* methods = *(nint**)link;
            var setWorkingDirectory = (delegate* unmanaged[Stdcall]<nint, char*, int>)methods[SetWorkingDirectorySlot];
            var setPath = (delegate* unmanaged[Stdcall]<nint, char*, int>)methods[SetPathSlot];
            fixed (char* target = targetPath)
                ThrowOnFailure(setPath(link, target));
            fixed (char* workingDirectory = Path.GetDirectoryName(targetPath))
                ThrowOnFailure(setWorkingDirectory(link, workingDirectory));

            var persistId = new Guid("0000010B-0000-0000-C000-000000000046");
            ThrowOnFailure(Marshal.QueryInterface(link, in persistId, out persist));
            var save = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)(*(nint**)persist)[SaveSlot];
            fixed (char* shortcut = linkPath)
                ThrowOnFailure(save(persist, shortcut, 0));
        }
        finally
        {
            if (persist != 0)
                Marshal.Release(persist);
            if (link != 0)
                Marshal.Release(link);
            if (initialized >= 0)
                CoUninitialize();
        }
    }

    private static void ThrowOnFailure(int result)
    {
        if (result < 0)
            throw new IOException($"Windows could not create the shell shortcut (0x{result:X8}).");
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
}
