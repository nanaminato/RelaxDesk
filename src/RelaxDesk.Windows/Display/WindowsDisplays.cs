using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Interop;

namespace RelaxDesk.Windows.Display;

public static class WindowsDisplays
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct NativeDisplay
    {
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string Name;
        public int X,Y,Width,Height,Rotation,DpiX,DpiY,Primary,Hdr;
    }
    [DllImport("RelaxDesk.Native.dll",CallingConvention=CallingConvention.Cdecl)]
    private static extern int rd_display_list([Out] NativeDisplay[] displays,uint capacity,out uint count,int includeHdr);
    public static DisplayInfo[] Enumerate(bool includeHdr=true,bool allowEmpty=false)
    {
        if(!includeHdr||allowEmpty)return WindowsMonitorMetadata.Enumerate(allowEmpty);
        try{return EnumerateNative();}
        catch(Exception error)when(error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException){return WindowsMonitorMetadata.Enumerate();}
    }
    public static IReadOnlySet<string> ReadVirtualDisplayIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DisplayDeviceIdentities.Read(out _, ids);
        return ids;
    }

    private static DisplayInfo[] EnumerateNative()
    {
        var buffer=new NativeDisplay[DisplayTopology.MaximumDisplays];NativeMethods.Check(rd_display_list(buffer,(uint)buffer.Length,out uint count,1));
        if(count is 0 or >DisplayTopology.MaximumDisplays)throw new InvalidDataException("Invalid native display count");
        var identities=DisplayDeviceIdentities.Read(out _);
        return DisplayTopology.Validate(buffer.Take((int)count).Select(d=>new DisplayInfo(d.Name,new(d.X,d.Y,d.Width,d.Height),d.Rotation,d.DpiX,d.DpiY,d.Primary!=0,d.Hdr<0?null:d.Hdr!=0,identities.GetValueOrDefault(d.Name))).ToArray());
    }
}

// A session binds the selected device and physical geometry. A topology change
// fails closed before further capture/input; a new session must re-enumerate.
public sealed class WindowsDisplaySelection
{
    public string Device {get;}
    public DisplayBounds Bounds {get;}
    public DisplayBounds VirtualDesktop {get;}
    public bool RequiresGdi {get;}
    private readonly DisplayInfo[] _snapshot;
    private readonly Dictionary<string, (DisplayInfo Geometry, uint Bit)> _geometryById;
    public DisplayInfo[] Topology=>_snapshot.ToArray();
    public WindowsDisplaySelection Select(string device)=>new(_snapshot,device);
    internal WindowsDisplaySelection RefreshInputGeometry(DisplayInfo[] current)
    {
        if (MatchesApproved(current)) return this;
        var next = new WindowsDisplaySelection(current, Device);
        // A geometry update must not grant access to a replacement output.
        foreach (var output in _snapshot)
        {
            if (Device != "all" && output.Id != Device) continue;
            if (output.Identity is null ||
                current.Count(d => d.Identity == output.Identity) != 1 ||
                !current.Any(d => d.Id == output.Id && d.Identity == output.Identity))
                throw new DisplayTopologyChangedException(current);
        }
        if (Device == "all" && current.Length != _snapshot.Length)
            throw new DisplayTopologyChangedException(current);
        return next;
    }
    public WindowsDisplaySelection(string? device):this(WindowsDisplays.Enumerate(),device){}
    public static WindowsDisplaySelection ForSharing(string? device, out bool independentOnly, string? expectedIdentity = null)
    {
        var displays = WindowsDisplays.Enumerate();
        if (expectedIdentity is not null && (device is null or "all" ||
            displays.Count(item => item.Identity == expectedIdentity) != 1 ||
            !displays.Any(item => item.Id.Equals(device, StringComparison.OrdinalIgnoreCase) && item.Identity == expectedIdentity)))
            throw new IOException("The authorized virtual display is no longer available.");
        return ForSharing(displays, device, out independentOnly);
    }

    public static WindowsDisplaySelection ForSharing(DisplayInfo[] displays, string? device, out bool independentOnly)
    {
        independentOnly = device == "all" && !DisplayTopology.FitsFrame(DisplayTopology.Union(displays)) &&
            displays.All(display => DisplayTopology.FitsFrame(display.Bounds));
        return new(displays, independentOnly ? null : device);
    }
    public static Task<WindowsDisplaySelection> WaitForConsoleOutput(string? device, TimeSpan timeout, CancellationToken cancellation,
        string? expectedIdentity = null)
        => WaitForConsoleOutput(device, timeout, () => WindowsDisplays.Enumerate(false, true), cancellation, expectedIdentity);

    internal static async Task<WindowsDisplaySelection> WaitForConsoleOutput(string? device, TimeSpan timeout,
        Func<DisplayInfo[]> read, CancellationToken cancellation, string? expectedIdentity = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    var displays = read();
                    string? selected = device;
                    bool found = displays.Length != 0 && (device is null or "all" ||
                        displays.Any(item => item.Id.Equals(device, StringComparison.OrdinalIgnoreCase)));
                    if (expectedIdentity is not null)
                    {
                        var matches = displays.Where(item => item.Identity == expectedIdentity).Take(2).ToArray();
                        found = matches.Length == 1;
                        if (found) selected = matches[0].Id;
                    }
                    if (found)
                    {
                        var selection = new WindowsDisplaySelection(displays, selected);
                        string[] allowed = selection.Device == "all" ? [.. displays.Select(item => item.Id), "all"] : [selection.Device];
                        if (DisplayTopologyAuthorization.CanTrack(new(displays, allowed, selection.Device, 1)))
                            return selection;
                    }
                }
                catch (DisplayMetadataUnavailableException) { }
                await Task.Delay(150, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new DisplayMetadataUnavailableException();
        }
    }
    public WindowsDisplaySelection(DisplayInfo[] displays,string? device)
    {
        _snapshot=DisplayTopology.Validate(displays);Bounds=DisplayTopology.Select(_snapshot,device);
        _geometryById = new(_snapshot.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _snapshot.Length; i++)
            _geometryById.Add(_snapshot[i].Id, (WithoutHdr(_snapshot[i]), 1u << i));
        Device=device=="all"?"all":device is null?_snapshot.Single(d=>d.Primary).Id:_snapshot.Single(d=>d.Id.Equals(device,StringComparison.OrdinalIgnoreCase)).Id;
        VirtualDesktop=DisplayTopology.Union(_snapshot);
        RequiresGdi=Device=="all"||_snapshot.Single(d=>d.Id.Equals(Device,StringComparison.OrdinalIgnoreCase)).Rotation!=0;
    }
    public InputGeometry InputGeometry=>new(new(Bounds.X,Bounds.Y,Bounds.Width,Bounds.Height),new(VirtualDesktop.X,VirtualDesktop.Y,VirtualDesktop.Width,VirtualDesktop.Height));
    public void EnsureCurrent()
    {
        EnsureCurrent(WindowsDisplays.Enumerate(false,true));
    }
    internal void EnsureCurrent(DisplayInfo[] now)
    {
        if (MatchesApproved(now)) return;
        var validated = DisplayTopology.Validate(now, true);
        throw new DisplayTopologyChangedException(validated.Select(WithoutHdr).ToArray());
    }

    private bool MatchesApproved(DisplayInfo[]? displays)
    {
        if (displays is null || displays.Length != _geometryById.Count) return false;
        // The approved topology is validated and limited to 32 displays. A
        // matching record for each distinct ID inherits those same invariants.
        uint seen = 0;
        foreach (var display in displays)
        {
            if (display?.Id is not { } id || !_geometryById.TryGetValue(id, out var expected) ||
                (seen & expected.Bit) != 0 || expected.Geometry != WithoutHdr(display)) return false;
            seen |= expected.Bit;
        }
        return true;
    }

    private static DisplayInfo WithoutHdr(DisplayInfo display) => display.Hdr is null ? display : display with { Hdr = null };
}
public sealed class DisplayTopologyChangedException(DisplayInfo[] displays):IOException("Display topology changed; old capture/input geometry is paused")
{public DisplayInfo[] Displays{get;}=DisplayTopology.Validate(displays,true);}
