using System.Runtime.InteropServices;

namespace RelaxPack.Bootstrapper;

internal static unsafe partial class FolderPicker
{
    public static bool TrySelect(nint owner, char* path, uint capacity)
    {
        const uint apartmentThreaded = 2;
        const int changedApartment = unchecked((int)0x80010106);
        int initialized = CoInitializeEx(0, apartmentThreaded);
        // The resizable shell picker requires an STA. Its classic mode also works in an MTA.
        if (initialized < 0 && initialized != changedApartment)
            return false;
        try
        {
            const uint fileSystemDirectories = 0x1;
            const uint resizable = 0x40;
            const uint hideNewFolder = 0x200;
            const int maxPath = 260;
            char* displayName = stackalloc char[maxPath];
            var options = new BrowseInfo
            {
                Owner = owner, DisplayName = (nint)displayName,
                Flags = fileSystemDirectories | (initialized >= 0 ? resizable | hideNewFolder : 0)
            };
            nint folder = SHBrowseForFolder(ref options);
            if (folder == 0)
                return false;
            try { return SHGetPathFromIDListEx(folder, path, capacity, 0) != 0; }
            finally { Marshal.FreeCoTaskMem(folder); }
        }
        finally
        {
            if (initialized >= 0)
                CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BrowseInfo
    {
        public nint Owner, Root, DisplayName, Title;
        public uint Flags;
        public nint Callback, CallbackData;
        public int Image;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("shell32.dll", EntryPoint = "SHBrowseForFolderW")]
    private static partial nint SHBrowseForFolder(ref BrowseInfo options);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetPathFromIDListEx(nint folder, char* path, uint capacity, uint flags);
}
