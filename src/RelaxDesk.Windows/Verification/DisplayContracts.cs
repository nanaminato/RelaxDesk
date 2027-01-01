using System.Diagnostics;
using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Verification;

public static class DisplayContracts
{
    public static void Run()
    {
        int count=0;void Check(bool result){if(!result)throw new IOException($"Display contract {count+1} failed");count++;}
        DisplayInfo primary=new("screen-1",new(0,0,1920,1080),0,96,96,true,false);
        DisplayInfo left=new("screen-2",new(-1080,-240,1080,1920),90,144,144,false,true);
        var selected=new WindowsDisplaySelection([primary,left],left.Id);Check(selected.RequiresGdi);Check(selected.Bounds==left.Bounds);
        var all=new WindowsDisplaySelection([primary,left],"all");Check(all.RequiresGdi);Check(all.Bounds==new DisplayBounds(-1080,-240,3000,1920));
        Check(!new WindowsDisplaySelection([primary,left],primary.Id).RequiresGdi);
        Check(new WindowsDisplaySelection([primary,left],"SCREEN-1").Device==primary.Id);
        selected.EnsureCurrent([left with{Hdr=null},primary with{Hdr=true}]);Check(true);
        DisplayInfo[] approved = [primary, left];
        DisplayInfo[] current = [left with { Hdr = null }, primary with { Hdr = null }];
        void PreviousGeometryCheck()
        {
            DisplayTopology.Validate(current, true);
            var normalized = current.Select(display => display with { Hdr = null }).ToArray();
            if (!approved.Select(display => display with { Hdr = null }).OrderBy(display => display.Id, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(normalized.OrderBy(display => display.Id, StringComparer.OrdinalIgnoreCase)))
                throw new IOException("Synthetic geometry fixture does not match");
        }
        static long MeasureGeometryAllocations(Action check)
        {
            for (int i = 0; i < 32; i++) check();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; i++) check();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        long previousBytes = MeasureGeometryAllocations(PreviousGeometryCheck);
        long currentBytes = MeasureGeometryAllocations(() => selected.EnsureCurrent(current));
        Check(previousBytes > 0 && currentBytes == 0);
        Console.WriteLine($"PASS 1024 synthetic two-display geometry checks: previous_allocated_bytes={previousBytes}, current_allocated_bytes={currentBytes}");
        foreach (DisplayInfo[] invalid in new DisplayInfo[][] { [primary, primary], [primary, null!] })
        {
            try { selected.EnsureCurrent(invalid); throw new IOException("Invalid topology accepted"); }
            catch (InvalidDataException) { Check(true); }
        }
        foreach(var changed in new[]{new[]{primary},new[]{primary,left with{Bounds=left.Bounds with{X=-1200}}},new[]{primary,left with{DpiX=192}},new[]{primary,left with{Rotation=270}},new[]{primary,left with{Identity=new string('a',64)}},new[]{primary,left with{Id="SCREEN-2"}}})
        {try{selected.EnsureCurrent(changed);throw new InvalidOperationException("Changed display accepted");}catch(IOException){Check(true);}}
        var geometry=selected.InputGeometry;
        var first=WindowsInputPlan.Build(new("move"),geometry)[0].Value.Mouse;
        var last=WindowsInputPlan.Build(new("move",X:65535,Y:65535),geometry)[0].Value.Mouse;
        Check(first is{X:10,Y:17,Flags:0xC001});Check(last.X==23582&&last.Y==65518);
        var whole=WindowsInputPlan.Build(new("move",X:65535,Y:65535),all.InputGeometry)[0].Value.Mouse;Check(whole.X==65525&&whole.Y==65518);
        CheckUnionViewportInput(all, Check);
        var sends=new List<NativeInput[]>();bool changedTopology=false;
        using(var input=new WindowsInputSession(batch=>{sends.Add(batch);return (uint)batch.Length;},()=>{},()=>{if(changedTopology)selected.EnsureCurrent([primary]);return geometry;}))
        {
            input.Inject(new("move"));input.Inject(new("key",VirtualKey:0xA2));Check(sends.Count==2);changedTopology=true;
            try{input.Inject(new("move",X:65535));throw new InvalidOperationException("Stale input injected");}catch(IOException){Check(sends.Count==2);}
            input.ReleaseAll();Check(sends.Count==3&&input.HeldCount==0&&WindowsInputPlan.IsUp(sends[^1][0]));
        }
        var original = primary with { Identity = new string('a', 64), Bounds = new(0, 0, 2560, 1440) };
        var target = new WindowsDisplaySelection([original], original.Id);
        var resized = original with { Bounds = new(0, 0, 1920, 1080) };
        var events = new List<NativeInput>();
        using (var worker = new WindowsInputSession(batch => { events.AddRange(batch); return (uint)batch.Length; },
            () => { }, () => { target.EnsureCurrent([resized]); return target.InputGeometry; }))
        {
            try { worker.Inject(new("key", VirtualKey: 65)); throw new InvalidOperationException("Stale key accepted"); }
            catch (DisplayTopologyChangedException) { Check(events.Count == 0); }
            target = target.RefreshInputGeometry([resized]);
            worker.Inject(new("move", X: 65535, Y: 65535));
            worker.Inject(new("key", VirtualKey: 65));
            Check(target.Bounds == resized.Bounds && events.Count == 2);
            worker.ReleaseAll();
        }
        Check(target.RefreshInputGeometry([original]).Bounds == original.Bounds);
        try { target.RefreshInputGeometry([resized with { Identity = new string('b', 64) }]); throw new InvalidOperationException("Replacement accepted"); }
        catch (DisplayTopologyChangedException) { Check(true); }
        Check(DisplayDeviceIdentities.StructureSizes.SequenceEqual(new[]{72,64,20,84,420}));
        var identities=DisplayDeviceIdentities.Read(out int identityStatus);Check(identities.Values.All(value=>value.Length==64&&value.All(char.IsAsciiHexDigit)));
        var before=GraphicsDiagnostics.Resources();var clock=Stopwatch.StartNew();var actual=WindowsDisplays.Enumerate();Check(actual.Length>0);var actualSelection=new WindowsDisplaySelection(actual,null);actualSelection.EnsureCurrent();Check(true);
        double enumerationMs=clock.Elapsed.TotalMilliseconds;clock.Restart();for(int i=0;i<100;i++)actualSelection.EnsureCurrent();double geometryMs=clock.Elapsed.TotalMilliseconds/100;
        Check(actual.Select(d=>d with{Hdr=null}).OrderBy(d=>d.Id).SequenceEqual(WindowsMonitorMetadata.Enumerate().OrderBy(d=>d.Id)));
        Check(GraphicsDiagnostics.Resources().Equals(before));
        try{using var missing=new DxgiCaptureBackend("RelaxDesk-Missing-Output");throw new IOException("Missing output captured");}catch(ExternalException error){Check(error.HResult==unchecked((int)0x887A0002));}
        Check(GraphicsDiagnostics.Resources().Equals(before));
        Console.WriteLine($"PASS {count} Windows display contracts: real metadata enumeration displays={actual.Length} identities={identities.Count} identity_status={identityStatus} enum_ms={enumerationMs:F2} geometry_check_mean_ms={geometryMs:F3}; synthetic negative-origin/rotation/DPI/input guards and missing-output resource cleanup; no valid desktop capture, system input or physical monitor acceptance");
    }

    private static void CheckUnionViewportInput(WindowsDisplaySelection all, Action<bool> check)
    {
        var bounds = all.Bounds;
        var fit = VideoViewport.Calculate(1500, 1200, bounds.Width, bounds.Height, new(0));
        var downscaled = VideoViewport.Calculate(1500, 1200, 1500, 960, new(0));
        var left = VideoViewport.Calculate(1500, 1200, bounds.Width, bounds.Height, new(100, 0, 0));
        var right = VideoViewport.Calculate(1500, 1200, bounds.Width, bounds.Height, new(100, 1, 1));
        foreach (double localDpi in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            // The viewer's DPI conversion yields physical client coordinates.
            // Host DPI and rotation are reflected in the desktop bounds already.
            check(!fit.TryNormalize(100 * localDpi, 50 * localDpi, false, out _, out _));
            CheckPoint(fit, 250 / localDpi, 360 / localDpi, localDpi, -580, 240, 1);
            CheckPoint(fit, 1000 / localDpi, 400 / localDpi, localDpi, 920, 320, 1);
            CheckPoint(downscaled, 250 / localDpi, 360 / localDpi, localDpi, -580, 240, 1);
            CheckPoint(downscaled, 1000 / localDpi, 400 / localDpi, localDpi, 920, 320, 1);
            CheckPoint(left, 300 / localDpi, 300 / localDpi, localDpi, -780, 60, 0);
            CheckPoint(right, 100 / localDpi, 200 / localDpi, localDpi, 520, 680, 0);
        }

        void CheckPoint(ViewportLayout viewport, double x, double y, double dpi, int expectedX, int expectedY, int tolerance)
        {
            check(viewport.TryNormalize(x * dpi, y * dpi, false, out int normalizedX, out int normalizedY));
            var move = WindowsInputPlan.Build(new("move", X: normalizedX, Y: normalizedY), all.InputGeometry)[0].Value.Mouse;
            int desktopX = bounds.X + (int)((long)move.X * bounds.Width / 65536);
            int desktopY = bounds.Y + (int)((long)move.Y * bounds.Height / 65536);
            check(move.Flags == 0xC001 && Math.Abs(desktopX - expectedX) <= tolerance && Math.Abs(desktopY - expectedY) <= tolerance);
        }
    }
}
