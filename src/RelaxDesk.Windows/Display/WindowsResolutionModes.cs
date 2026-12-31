using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Display;

internal interface IResolutionModes
{
    DesktopSize[] Available(DisplayInfo display);
    bool Apply(DisplayInfo display, DesktopSize size, bool restoring);
    DisplayInfo[] ReadTopology();
}

internal sealed class WindowsResolutionModes : IResolutionModes
{
    // DEVMODEW display union. No driver-specific payload is requested.
    [StructLayout(LayoutKind.Explicit, Size = 220)]
    private struct Mode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(84)] public uint Orientation;
        [FieldOffset(168)] public int Bits;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
        [FieldOffset(180)] public uint Flags;
        [FieldOffset(184)] public int Frequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string device, int index, ref Mode mode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, ref Mode mode, nint window, uint flags, nint param);

    private const uint Test = 2, WidthField = 0x80000, HeightField = 0x100000;
    private static readonly object EnumerationLock = new();

    public DisplayInfo[] ReadTopology() => WindowsDisplays.Enumerate(false, true);

    private static bool Current(DisplayInfo expected, out Mode current)
    {
        current = new Mode { Size = 220 };
        var virtualIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = DisplayDeviceIdentities.Read(out int status, virtualIds);
        return status == 0 && expected.Identity != null && ids.GetValueOrDefault(expected.Id) == expected.Identity &&
            !virtualIds.Contains(expected.Id) && EnumDisplaySettings(expected.Id, -1, ref current) &&
            current.Width == expected.Bounds.Width && current.Height == expected.Bounds.Height &&
            current.Orientation * 90 == expected.Rotation && current.Bits == 32;
    }

    public DesktopSize[] Available(DisplayInfo display)
    {
        lock (EnumerationLock)
        {
            if (!Current(display, out var current)) return [];
            var modes = new HashSet<DesktopSize>();
            for (int i = 0; i < 4096; i++)
            {
                Mode mode = new() { Size = 220 };
                if (!EnumDisplaySettings(display.Id, i, ref mode)) break;
                if (mode.Bits != current.Bits || mode.Orientation != current.Orientation ||
                    mode.Frequency != current.Frequency || mode.Flags != current.Flags) continue;
                var size = new DesktopSize(mode.Width, mode.Height);
                if (size.Fits()) modes.Add(size);
            }
            return modes.OrderByDescending(m => m.Width * m.Height).ThenByDescending(m => m.Width).ToArray();
        }
    }

    public bool Apply(DisplayInfo display, DesktopSize size, bool restoring)
    {
        lock (EnumerationLock)
        {
            if (!restoring && !InteractiveConsole()) return false;
            if (!Current(display, out var mode)) return false;
            mode.Width = size.Width;
            mode.Height = size.Height;
            // Do not request rotation, refresh, position or a registry update.
            mode.Fields = WidthField | HeightField;
            if (ChangeDisplaySettingsEx(display.Id, ref mode, 0, Test, 0) != 0 ||
                !Current(display, out _) || !restoring && !InteractiveConsole()) return false;
            return ChangeDisplaySettingsEx(display.Id, ref mode, 0, 0, 0) == 0;
        }
    }

    internal static bool InteractiveConsole()
    {
        var session = WindowsSessionAccess.Read();
        return session.Denial == null && session.SessionId == session.ConsoleSessionId &&
            session.InputDesktop == "Default" && session.ThreadDesktop == "Default";
    }
}
