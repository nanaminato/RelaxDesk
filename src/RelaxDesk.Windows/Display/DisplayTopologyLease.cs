using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RelaxDesk.Windows.Display;

public sealed class DisplayTopologyLease
{
    private const uint AllPaths = 1, ActivePaths = 2;
    private const uint PathActive = 1, IndirectVirtual = 17, InvalidModeIndex = uint.MaxValue;
    private const uint Supplied = 0x20, Validate = 0x40, Apply = 0x80, AllowChanges = 0x400;
    private const uint DatabaseCurrent = 0x0F;
    private const int InsufficientBuffer = 122;
    private readonly DisplayPath[] _originalPaths;
    private readonly DisplayMode[] _originalModes;
    private DisplayPath? _virtualPath;

    public DisplayTopologyLease()
    {
        (_originalPaths, _originalModes) = Read(ActivePaths);
        if (!_originalPaths.Any(path => path.Target.Technology != IndirectVirtual &&
                !IsRelaxDeskAdapter(path.Target.Adapter.Low, path.Target.Adapter.High)))
            throw new InvalidOperationException("An active physical display is required to start a virtual display lease.");
        Check(SetDisplayConfig((uint)_originalPaths.Length, _originalPaths, (uint)_originalModes.Length, _originalModes,
            Supplied | Validate), "The original display configuration could not be validated for restoration");
    }

    public bool TryAttach(string deviceInstance, out string? display)
    {
        display = null;
        var (paths, _) = Read(AllPaths);
        var candidates = paths.Where(path => path.Target.Available != 0 &&
                string.Equals(AdapterInstance(path.Target.Adapter), deviceInstance, StringComparison.OrdinalIgnoreCase))
            .GroupBy(path => (path.Target.Adapter, path.Target.Id)).ToArray();
        if (candidates.Length == 0) return false;
        if (candidates.Length != 1) throw new InvalidOperationException("The driver must expose one virtual monitor.");
        var sourcesInUse = _originalPaths.Select(path => (path.Source.Adapter, path.Source.Id)).ToHashSet();
        var selected = candidates[0]
            .Where(path => !sourcesInUse.Contains((path.Source.Adapter, path.Source.Id)))
            .OrderByDescending(path => (path.Flags & PathActive) != 0).FirstOrDefault();
        if (selected.Target.Available == 0)
            throw new InvalidOperationException("No independent source path is available for the virtual monitor.");

        // Preserve active physical source/target modes in extended mode.
        // Windows chooses the new monitor's mode from the driver's advertised modes.
        selected.Flags = PathActive;
        selected.Source.ModeIndex = InvalidModeIndex;
        selected.Target.ModeIndex = InvalidModeIndex;
        ApplyTemporary([.. _originalPaths, selected], _originalModes);
        _virtualPath = selected;
        var (active, _) = Read(ActivePaths);
        var output = active.Where(path => SameTarget(path, selected)).ToArray();
        if (output.Length != 1 || !MatchesActivePaths(active, selected, privacy: false))
            throw new InvalidOperationException("Windows did not activate the requested display topology.");
        var name = new SourceName
        {
            Header = new() { Type = 1, Size = (uint)Marshal.SizeOf<SourceName>(), Adapter = output[0].Source.Adapter, Id = output[0].Source.Id }
        };
        Check(GetSourceName(ref name), "The active virtual display name could not be resolved");
        display = name.Name;
        if (string.IsNullOrWhiteSpace(display)) throw new InvalidOperationException("The virtual display name is empty.");
        return true;
    }

    public void EnablePrivacy()
    {
        if (_virtualPath is not { } selected || !IsIntact(privacy: false))
            throw new InvalidOperationException("The virtual display topology changed before privacy mode could start.");
        var (active, modes) = Read(ActivePaths);
        var current = active.Single(path => SameTarget(path, selected));
        var privateModes = new List<DisplayMode>(2);
        CopyMode(ref current.Source.ModeIndex, makePrimary: true);
        CopyMode(ref current.Target.ModeIndex, makePrimary: false);
        DisplayPath[] privatePaths = [current];
        DisplayMode[] requestedModes = [.. privateModes];
        Check(SetDisplayConfig(1, privatePaths, (uint)requestedModes.Length, requestedModes, Supplied | Validate),
            "The virtual-only display topology is unsupported");
        Check(SetDisplayConfig(1, privatePaths, (uint)requestedModes.Length, requestedModes, Supplied | Apply),
            "The virtual-only display topology could not be applied");
        if (!IsIntact(privacy: true))
            throw new InvalidOperationException("Windows did not disable the other display outputs.");

        void CopyMode(ref uint index, bool makePrimary)
        {
            if (index == InvalidModeIndex) return;
            uint destination = (uint)privateModes.Count;
            var mode = modes[index];
            if (makePrimary) mode.SourceX = mode.SourceY = 0;
            privateModes.Add(mode);
            index = destination;
        }
    }

    private static void ApplyTemporary(DisplayPath[] paths, DisplayMode[] modes)
    {
        Check(SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes, Supplied | Validate | AllowChanges),
            "The virtual display topology is unsupported");
        Check(SetDisplayConfig((uint)paths.Length, paths, (uint)modes.Length, modes, Supplied | Apply | AllowChanges),
            "The virtual display topology could not be applied");
    }

    public bool IsIntact(bool privacy) =>
        _virtualPath is { } selected && MatchesActivePaths(Read(ActivePaths).Paths, selected, privacy);

    public static bool IsOnlyActiveDisplay(string identity)
    {
        var paths = Read(ActivePaths).Paths;
        var identities = DisplayDeviceIdentities.Read(out _);
        return paths.Length == 1 && identities.Count == 1 && identities.Values.Contains(identity);
    }

    private bool MatchesActivePaths(DisplayPath[] active, DisplayPath selected, bool privacy) =>
        active.Count(path => SameTarget(path, selected)) == 1 &&
        (privacy ? active.Length == 1 : active.Length == _originalPaths.Length + 1 &&
            _originalPaths.All(original => active.Any(path => SameTarget(path, original))));

    public bool Restore()
    {
        // These flags deliberately omit SAVE_TO_DATABASE. Windows' default
        // topology is preserved as a fallback for unplugged or renumbered outputs.
        if (SetDisplayConfig((uint)_originalPaths.Length, _originalPaths, (uint)_originalModes.Length, _originalModes,
            Supplied | Apply) != 0) return false;
        return MatchesOriginal();
    }

    public bool MatchesOriginal()
    {
        var (active, modes) = Read(ActivePaths);
        return active.Length == _originalPaths.Length && _originalPaths.All(original =>
            active.Any(path => SameTarget(path, original) && path.Source.Adapter == original.Source.Adapter &&
                path.Source.Id == original.Source.Id && path.Target.Rotation == original.Target.Rotation &&
                path.Target.Scaling == original.Target.Scaling && path.Target.RefreshNumerator == original.Target.RefreshNumerator &&
                path.Target.RefreshDenominator == original.Target.RefreshDenominator &&
                SameSourceGeometry(path.Source.ModeIndex, modes, original.Source.ModeIndex, _originalModes)));
    }

    private static bool SameSourceGeometry(uint current, DisplayMode[] modes, uint original, DisplayMode[] originalModes)
    {
        if (current >= modes.Length || original >= originalModes.Length) return false;
        var observed = modes[current];
        var expected = originalModes[original];
        return observed.SourceWidth == expected.SourceWidth && observed.SourceHeight == expected.SourceHeight &&
            observed.SourcePixelFormat == expected.SourcePixelFormat &&
            observed.SourceX == expected.SourceX && observed.SourceY == expected.SourceY;
    }

    public static void RestoreSavedConfiguration() =>
        Check(SetDisplayConfig(0, null, 0, null, DatabaseCurrent | Apply), "Windows could not restore its saved display configuration");

    private static bool SameTarget(DisplayPath left, DisplayPath right) =>
        left.Target.Adapter == right.Target.Adapter && left.Target.Id == right.Target.Id;

    internal static bool IsRelaxDeskAdapter(uint low, int high) =>
        AdapterInstance(new(low, high))?.StartsWith($@"SWD\{VirtualDisplayDevice.HardwareId}\",
            StringComparison.OrdinalIgnoreCase) == true;

    private static string? AdapterInstance(Luid adapter)
    {
        var name = new AdapterName { Header = new() { Type = 4, Size = (uint)Marshal.SizeOf<AdapterName>(), Adapter = adapter } };
        if (GetAdapterName(ref name) != 0 || string.IsNullOrWhiteSpace(name.Path)) return null;
        var key = new PropertyKey { Format = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Id = 256 };
        var data = new byte[2048];
        uint size = (uint)data.Length;
        return GetInterfaceProperty(name.Path, ref key, out uint type, data, ref size, 0) == 0 &&
            type == 0x12 && size >= 2 && size <= data.Length
                ? System.Text.Encoding.Unicode.GetString(data, 0, (int)size).TrimEnd('\0') : null;
    }

    private static (DisplayPath[] Paths, DisplayMode[] Modes) Read(uint flags)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            Check(GetDisplayConfigBufferSizes(flags, out uint paths, out uint modes), "Could not read display topology size");
            if (paths > 512 || modes > 1024) throw new InvalidOperationException("Unexpected display topology size.");
            var pathData = new DisplayPath[Math.Max(1, paths)];
            var modeData = new DisplayMode[Math.Max(1, modes)];
            int result = QueryDisplayConfig(flags, ref paths, pathData, ref modes, modeData, 0);
            if (result == InsufficientBuffer) continue;
            Check(result, "Could not read display topology");
            return (pathData[..(int)paths], modeData[..(int)modes]);
        }
        throw new InvalidOperationException("The display topology is changing.");
    }

    private static void Check(int result, string operation)
    {
        if (result != 0) throw new Win32Exception(result, $"{operation} (Windows error {result}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Luid(uint Low, int High);
    [StructLayout(LayoutKind.Sequential)]
    private struct Source { public Luid Adapter; public uint Id, ModeIndex, Status; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Target
    {
        public Luid Adapter;
        public uint Id, ModeIndex, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, ScanLine, Available, Status;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayPath { public Source Source; public Target Target; public uint Flags; }
    // A DISPLAYCONFIG_MODE_INFO is a 16-byte header and a 48-byte union.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct DisplayMode
    {
        [FieldOffset(16)] public uint SourceWidth;
        [FieldOffset(20)] public uint SourceHeight;
        [FieldOffset(24)] public uint SourcePixelFormat;
        [FieldOffset(28)] public int SourceX;
        [FieldOffset(32)] public int SourceY;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader { public uint Type, Size; public Luid Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayPath[] pathData,
        ref uint modes, [Out] DisplayMode[] modeData, nint topology);
    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint paths, DisplayPath[]? pathData, uint modes, DisplayMode[]? modeData, uint flags);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetAdapterName(ref AdapterName name);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetSourceName(ref SourceName name);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_PropertyW", CharSet = CharSet.Unicode)]
    private static extern int GetInterfaceProperty(string devicePath, ref PropertyKey key, out uint type,
        [Out] byte[] value, ref uint size, uint flags);
}
