using System.Runtime.InteropServices;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Interop;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Verification;

public static class WindowsContracts
{
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern nint LoadCursor(nint instance, nint id);

    public static unsafe void Run()
    {
        int count = 0;
        void Check(bool result) { if (!result) throw new InvalidDataException($"Windows contract {count + 1} failed"); count++; }
        using (var stop = new CancellationTokenSource())
        using (var frameWait = new VideoFrameWait(stop.Token))
        {
            Check(!frameWait.WaitForCancellation(TimeSpan.Zero));
            Check(!frameWait.WaitForCancellation(TimeSpan.FromMilliseconds(12)));
            stop.CancelAfter(TimeSpan.FromMilliseconds(30));
            Check(frameWait.WaitForCancellation(TimeSpan.FromSeconds(2)));
            Check(frameWait.WaitForCancellation(TimeSpan.Zero));
        }
        Check(KeyboardInjectionFlags.ForVirtualKey(0x41, false) == 0);
        Check(KeyboardInjectionFlags.ForVirtualKey(0x08, true) == 2);
        Check(KeyboardInjectionFlags.ForVirtualKey(0xA2, false) == 0);
        Check(KeyboardInjectionFlags.ForVirtualKey(0xA3, false) == 1);
        Check(KeyboardInjectionFlags.ForVirtualKey(0xA5, true) == 3);
        Check(KeyboardInjectionFlags.ForVirtualKey(0x25, false) == 1);
        Check(Marshal.SizeOf<NativeMethods.FrameInfo>() == 72);
        Check(Marshal.SizeOf<EncodeTiming>() == 96);
        Check(Marshal.SizeOf<DecodeTiming>() == 48);
        Check(Marshal.SizeOf<RenderTiming>() == 80);
        Check(Marshal.SizeOf<NativeResources>() == 56);
        byte[] native = [1, 2, 3, 4];
        fixed (byte* address = native)
        {
            byte[] firstShape = NativeMethods.Copy((nint)address, (uint)native.Length);
            Check(ReferenceEquals(firstShape, NativeMethods.Copy((nint)address, (uint)native.Length, firstShape)));
            native[0] = 9;
            byte[] secondShape = NativeMethods.Copy((nint)address, (uint)native.Length, firstShape);
            Check(!ReferenceEquals(firstShape, secondShape) && firstShape[0] == 1 && secondShape[0] == 9);
        }
        var metadata = new CaptureMetadata(123, 1, new byte[16], new byte[24], 0, 0, true, 2, 1, 1, 4, 0, 0, [10, 20, 30, 255]);
        var roundtrip = CaptureMetadataCodec.Decode(CaptureMetadataCodec.Encode(metadata));
        var embedded = metadata with { PointerType = CaptureMetadata.HostManagedPointer, PointerVisible = false, PointerShape = [] };
        var embeddedWire = CaptureMetadataCodec.Encode(embedded);
        Check(CaptureMetadataCodec.UsesHostPointer(embeddedWire) && CaptureMetadataCodec.Decode(embeddedWire).UsesHostPointer);
        var legacyWire = CaptureMetadataCodec.Encode(embedded with { PointerType = 0 });
        Check(!CaptureMetadataCodec.UsesHostPointer(legacyWire) && !CaptureMetadataCodec.Decode(legacyWire).UsesHostPointer);
        Check(CaptureMetadataCodec.UsesHostPointer(CaptureMetadataCodec.Encode(metadata)));
        Check(roundtrip.Timestamp == 123 && roundtrip.DirtyRectangles.Length == 16 && roundtrip.MoveRectangles.Length == 24 && roundtrip.PointerShape.SequenceEqual(metadata.PointerShape));
        var largerPointer = metadata with { PointerWidth = 32, PointerHeight = 32, PointerPitch = 128, PointerShape = new byte[4096] };
        var pointerEncoder = new CaptureMetadataCodec.PointerEncoder();
        byte[] compact = pointerEncoder.Encode(largerPointer);
        Check(compact[0] == 2 && compact.Length < 256 && CaptureMetadataCodec.Decode(compact).PointerShape.SequenceEqual(largerPointer.PointerShape));
        Check(CaptureMetadataCodec.Encode(largerPointer)[0] == 1);
        var nativePointer = new CaptureMetadataCodec.NativePointerDecoder();
        Check(nativePointer.Decode(compact).SequenceEqual(CaptureMetadataCodec.Encode(largerPointer)));
        var movedPointer = largerPointer with { PointerX = 23, DirtyRectangles = [] };
        Check(nativePointer.Decode(pointerEncoder.Encode(movedPointer)).SequenceEqual(CaptureMetadataCodec.Encode(movedPointer)));
        var changedPointer = movedPointer with { PointerShape = Enumerable.Repeat((byte)42, 4096).ToArray() };
        Check(nativePointer.Decode(pointerEncoder.Encode(changedPointer)).SequenceEqual(CaptureMetadataCodec.Encode(changedPointer)));
        compact[64 + 16 + 24 + 3] = 127;
        try { CaptureMetadataCodec.Decode(compact); throw new Exception("Oversized pointer was accepted"); }
        catch (InvalidDataException) { count++; }
        try { nativePointer.Decode(compact); throw new Exception("Oversized pointer reached the native renderer"); }
        catch (InvalidDataException) { count++; }
        byte[] pixel = [100, 100, 100, 255]; PointerCompositor.Apply(pixel, 1, 1, metadata); Check(pixel.SequenceEqual(new byte[] { 10, 20, 30, 255 }));
        pixel = [100, 100, 100, 255]; PointerCompositor.Apply(pixel, 1, 1, metadata with { PointerType = 4, PointerShape = [255, 0, 255, 255] }); Check(pixel.SequenceEqual(new byte[] { 155, 100, 155, 255 }));
        pixel = [100, 100, 100, 255]; PointerCompositor.Apply(pixel, 1, 1, metadata with { PointerType = 1, PointerHeight = 2, PointerPitch = 1, PointerShape = [128, 128] }); Check(pixel.SequenceEqual(new byte[] { 155, 155, 155, 255 }));
        pixel = [0, 255, 0, 255]; PointerCompositor.Apply(pixel, 1, 1, metadata with { PointerType = 1, PointerHeight = 2, PointerPitch = 1, PointerShape = [128, 128] }); Check(pixel.SequenceEqual(new byte[] { 73, 73, 73, 255 }));
        pixel = [0, 255, 0, 255]; PointerCompositor.Apply(pixel, 1, 1, metadata with { PointerType = 4, PointerShape = [255, 255, 255, 255] }); Check(pixel.SequenceEqual(new byte[] { 73, 73, 73, 255 }));
        pixel = [100, 100, 100, 255]; PointerCompositor.Apply(pixel, 1, 1, metadata with { PointerX = -1 }); Check(pixel.SequenceEqual(new byte[] { 100, 100, 100, 255 }));
        foreach (var invalid in new[] { metadata with { PointerPitch = 1 }, metadata with { PointerType = 3 }, metadata with { PointerShape = [1] }, metadata with { PointerType = 4, PointerShape = [0, 0, 0, 128] } })
        { try { PointerCompositor.Validate(invalid); throw new Exception("Malformed pointer accepted"); } catch (InvalidDataException) { count++; } }
        try { CaptureMetadataCodec.Decode(new byte[63]); throw new Exception("Short metadata accepted"); } catch (InvalidDataException) { count++; }

        // PointerSyncTracker deduplication, multi-monitor visibility, UAC HostManaged, and fallback contracts.
        bool globalVisible = true;
        var tracker = new PointerSyncTracker(() => globalVisible);
        byte[] arrowBytes = new byte[16 * 16 * 4];
        for (int i = 0; i < arrowBytes.Length; i += 4) { arrowBytes[i] = 20; arrowBytes[i + 1] = 40; arrowBytes[i + 2] = 60; arrowBytes[i + 3] = 255; }
        var dxgiArrow = new CaptureMetadata(10, 1, [], [], 50, 60, true, 2, 16, 16, 64, 0, 0, arrowBytes);
        using (var release = new ManualResetEventSlim(false))
        using (var started = new ManualResetEventSlim(false))
        {
            int queries = 0;
            var reader = new PointerObservationReader(() =>
            {
                Interlocked.Increment(ref queries);
                started.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return false;
            });
            var hidden = new PointerObservation(dxgiArrow with { PointerVisible = false }, 1, 0, "dxgi");
            var queue = new RelaxDesk.Core.Media.LatestQueue<PointerObservation>(8);
            try
            {
                var pending = reader.Read(hidden, default).AsTask();
                Check(started.Wait(TimeSpan.FromSeconds(2)));
                for (int i = 0; i < 100; i++) Check(queue.Write(hidden));
                Check(queue.Depth == 8 && queue.Dropped == 92);
                Check(pending.Wait(TimeSpan.FromSeconds(1)));
                Check(reader.Read(hidden, default).AsTask().Wait(TimeSpan.FromSeconds(1)));
                Check(queries == 1);
                Check(reader.Read(new(dxgiArrow, 2, 1, "dxgi"), default).AsTask().Result is
                    { DisplayGeneration: 2, Mode: RemoteCursorMode.Shape });
            }
            finally { release.Set(); }
        }
        var firstEmit = tracker.Observe(dxgiArrow, 1, isDxgi: true);
        Check(firstEmit is { Mode: RemoteCursorMode.Shape, Width: 16, Height: 16, DisplayGeneration: 1 });
        string binding = new('A', 64);
        string sessionId = CursorDiagnostics.SessionId(binding);
        Check(sessionId.Length == 32 && !sessionId.Contains(binding) &&
            sessionId == CursorDiagnostics.SessionId(binding) && sessionId != CursorDiagnostics.SessionId(new string('B', 64)));
        string descriptor = CursorDiagnostics.Describe(firstEmit!);
        Check(descriptor == CursorDiagnostics.Describe(firstEmit! with { Data = (byte[])firstEmit!.Data!.Clone() }) &&
            descriptor != CursorDiagnostics.Describe(firstEmit! with { Data = [1] }) &&
            descriptor.Contains("hotspot_x=0") && !descriptor.Contains("pointer_x"));
        // Moving coordinates (PointerX/PointerY) or cloning identical shape bytes must not re-send.
        Check(tracker.Observe(dxgiArrow with { PointerX = 300, PointerY = 400 }, 1, isDxgi: true) is null);
        Check(tracker.Observe(dxgiArrow with { PointerX = 310, PointerY = 420, PointerShape = (byte[])arrowBytes.Clone() }, 1, isDxgi: true) is null);
        // Hotspot change (e.g. Arrow -> Hand with different hotspot) emits immediately.
        Check(tracker.Observe(dxgiArrow with { HotspotX = 6 }, 1, isDxgi: true) is { Mode: RemoteCursorMode.Shape, HotspotX: 6 });
        // Off-monitor DXGI PointerVisible=false while global cursor is visible must NOT hide Viewer cursor.
        Check(tracker.Observe(dxgiArrow with { PointerVisible = false, HotspotX = 6 }, 1, isDxgi: true) is null);
        // Explicit global cursor hide (ShowCursor(FALSE)) emits Hidden once.
        globalVisible = false;
        Check(tracker.Observe(dxgiArrow with { PointerVisible = false, HotspotX = 6 }, 1, isDxgi: true) is { Mode: RemoteCursorMode.Hidden, DisplayGeneration: 1 });
        Check(tracker.Observe(dxgiArrow with { PointerVisible = false, HotspotX = 6 }, 1, isDxgi: true) is null);
        // Re-showing same shape re-emits Shape.
        globalVisible = true;
        Check(tracker.Observe(dxgiArrow with { HotspotX = 6 }, 1, isDxgi: true) is { Mode: RemoteCursorMode.Shape, HotspotX: 6 });
        // Oversized or malformed cursor safely falls back to Default arrow without throwing.
        Check(tracker.Observe(new(10, 1, [], [], 0, 0, true, 2, 512, 512, 2048, 0, 0, new byte[512 * 512 * 4]), 1, isDxgi: true) is { Mode: RemoteCursorMode.Default });
        Check(tracker.Observe(new(10, 1, [], [], 0, 0, true, 2, 512, 512, 2048, 0, 0, new byte[512 * 512 * 4]), 1, isDxgi: true) is null);
        // UAC secure desktop HostManagedPointer transitions cleanly and returns to Default/Shape.
        Check(tracker.Observe(dxgiArrow with { PointerVisible = false, PointerType = CaptureMetadata.HostManagedPointer, PointerShape = [] }, 2, isDxgi: false) is { Mode: RemoteCursorMode.HostManaged, DisplayGeneration: 2 });
        Check(tracker.Observe(dxgiArrow with { PointerVisible = false, PointerType = CaptureMetadata.HostManagedPointer, PointerShape = [] }, 2, isDxgi: false) is null);
        Check(tracker.ResetToDefault(2) is { Mode: RemoteCursorMode.Default, DisplayGeneration: 2 });
        Check(tracker.ResetToDefault(2) is null);
        tracker.Invalidate();
        Check(tracker.ResetToDefault(3) is { Mode: RemoteCursorMode.Default, DisplayGeneration: 3 });
        // StripMetadata removes shape payload while preserving HostManagedPointer and desktop geometry.
        var stripped = PointerSyncTracker.StripMetadata(dxgiArrow);
        Check(stripped.PointerShape.Length == 0 && !stripped.PointerVisible && stripped.PointerType == 0 && stripped.PointerX == 50 && stripped.PointerY == 60);
        var strippedManaged = PointerSyncTracker.StripMetadata(dxgiArrow with { PointerType = CaptureMetadata.HostManagedPointer });
        Check(strippedManaged.PointerType == CaptureMetadata.HostManagedPointer && strippedManaged.PointerShape.Length == 0);

        var hand = WindowsCursorShape.ReadShape(LoadCursor(0, 32649));
        var text = WindowsCursorShape.ReadShape(LoadCursor(0, 32513));
        Check(hand is { PointerVisible: true, PointerShape.Length: > 0 });
        Check(text is { PointerVisible: true, PointerShape.Length: > 0 });
        Check(!hand!.PointerShape.AsSpan().SequenceEqual(text!.PointerShape));
        Check(WindowsCursorShape.ReadShape(0) is null);
        var wgcTracker = new PointerSyncTracker(() => throw new InvalidOperationException("WGC already sampled visibility"));
        Check(wgcTracker.ObserveWgc(hand, 4) is { Mode: RemoteCursorMode.Shape, DisplayGeneration: 4 });
        Check(wgcTracker.ObserveWgc(hand, 4) is null);
        Check(wgcTracker.ObserveWgc(text, 4) is { Mode: RemoteCursorMode.Shape, DisplayGeneration: 4 });
        Check(wgcTracker.ObserveWgc(null, 4) is { Mode: RemoteCursorMode.Default });
        Check(wgcTracker.ObserveWgc(text with { PointerVisible = false }, 4) is { Mode: RemoteCursorMode.Hidden });
        Check(wgcTracker.ObserveWgc(embedded, 4) is { Mode: RemoteCursorMode.HostManaged });
        Console.WriteLine($"PASS {count} Windows ABI, metadata, pointer and frame wait contracts");
    }
}
