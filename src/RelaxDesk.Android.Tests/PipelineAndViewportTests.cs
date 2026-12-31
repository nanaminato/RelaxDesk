using System.Buffers.Binary;
using System.IO.Compression;
using RelaxDesk.Core.Media;
using RelaxDesk.Mobile.Media;

namespace RelaxDesk.Android.Tests;

internal static class PipelineAndViewportTests
{
    public static int Run()
    {
        int checks = 0;
        void Check(bool pass, string msg)
        {
            if (!pass) throw new InvalidOperationException(msg);
            checks++;
        }

        byte[] idr = [0, 0, 0, 1, 0x67, 0x42, 0, 0, 1, 0x68, 0xce, 0, 0, 0, 1, 0x65, 0x88];
        byte[] delta = [0, 0, 1, 0x41, 0x9a];
        MediaFrame Frame(long seq, bool key = false) =>
            new(MediaCodec.H264, seq, seq * 166_666, 1920, 1080, key, true, 0, 0, [], key ? idr : delta, 1, 1);

        // 1. BoundedAvcQueue: dependency-aware drop & keyframe recovery
        int keyRequests = 0;
        var queue = new BoundedAvcQueue(capacity: 2, onKeyFrameNeeded: () => keyRequests++);
        Check(!queue.TryEnqueue(Frame(1, false), out var r1) && r1 == VideoDropReason.AwaitingKeyFrame, "Drop delta before first IDR");
        Check(queue.TryEnqueue(Frame(2, true), out var r2) && r2 == VideoDropReason.None, "Accept first IDR");
        Check(queue.TryEnqueue(Frame(3, false), out var r3) && r3 == VideoDropReason.None, "Accept delta 1");
        Check(queue.Depth == 2, "Queue depth at capacity");
        // Overflow on delta 2 must evict backlog and request keyframe, not drop single P-frame
        Check(!queue.TryEnqueue(Frame(4, false), out var r4) && r4 == VideoDropReason.QueueOverflow, "Overflow triggers drop");
        Check(queue.Depth == 0 && keyRequests >= 1, "Overflow clears stale backlog and requests keyframe");
        Check(!queue.TryEnqueue(Frame(5, false), out var r5) && r5 == VideoDropReason.AwaitingKeyFrame, "Post-overflow delta dropped until IDR");
        Check(queue.TryEnqueue(Frame(6, true), out var r6) && r6 == VideoDropReason.None && queue.Depth == 1, "Fresh IDR recovers queue");
        Check(queue.TryDequeue(out var dq) && dq.Frame.Sequence == 6 && dq.Action == FrameAction.Reconfigure, "Recovered frame is Reconfigure");

        // 2. PointerMetadataParser: v1 raw + v2 Brotli + shape version caching
        var parser = new PointerMetadataParser();
        byte[] shape = new byte[256];
        for (int i = 0; i < 32; i++) shape[i] = 255;
        byte[] metaV1 = BuildMetadata(version: 1, x: 320, y: 240, visible: true, type: 2, w: 4, h: 8, pitch: 16, hx: 1, hy: 2, shape);
        Check(parser.TryParse(metaV1, out var p1) && p1 is { Visible: true, X: 320, Y: 240, HotspotX: 1, HotspotY: 2, ShapeVersion: 1 }, "Parse v1 pointer metadata");
        Check(parser.TryParse(metaV1, out var p1Again) && p1Again is { ShapeVersion: 1 }, "Unchanged v1 shape keeps version");

        byte[] compressed = new byte[256];
        BinaryPrimitives.WriteInt32LittleEndian(compressed, shape.Length);
        Check(BrotliEncoder.TryCompress(shape, compressed.AsSpan(4), out int written, quality: 1, window: 10), "Compress test shape");
        byte[] metaV2 = BuildMetadata(version: 2, x: 500, y: 600, visible: true, type: 2, w: 4, h: 8, pitch: 16, hx: 2, hy: 3, compressed[..(written + 4)]);
        Check(parser.TryParse(metaV2, out var p2) && p2 is { Visible: true, X: 500, Y: 600 } && p2.Shape.Span.SequenceEqual(shape), "Parse v2 Brotli pointer metadata");

        // 3. ViewportMapper: direct touch, relative touchpad, zoom/pan, reverse mapping
        var mapper = new ViewportMapper();
        mapper.SetViewSize(2304, 1440);
        mapper.SetVideoSize(1920, 1080);
        Check(mapper.TryGetFittedRect(out float left, out float top, out float width, out float height) &&
              Math.Abs(width - 2304f) < 1f && top > 0, "16:9 video letterboxed cleanly in 16:10 tablet view");
        Check(mapper.TryViewToNormalized(left, top, false, out int nx0, out int ny0) && nx0 == 0 && ny0 == 0, "Top-left maps to (0,0)");
        Check(mapper.TryViewToNormalized(left + width - 1, top + height - 1, false, out int nx1, out int ny1) && nx1 == 65535 && ny1 == 65535, "Bottom-right maps to (65535,65535)");
        Check(mapper.TryApplyRelativeDelta(-100f, -50f, 1.0f, out int rx, out int ry) && rx < 65535 && ry < 65535, "Relative touchpad moves cursor");
        Check(!mapper.TrySyncRemotePointer(p1!) && mapper.CursorNormalizedX == rx && mapper.CursorNormalizedY == ry,
            "Delayed visible remote position cannot rewind a locally owned pointer after finger release");
        var absent = p1! with { X = 0, Y = 0, Visible = false, Type = RemotePointerType.None, Shape = ReadOnlyMemory<byte>.Empty };
        Check(!mapper.TrySyncRemotePointer(absent) && mapper.CursorNormalizedX == rx && mapper.CursorNormalizedY == ry,
            "Idle frame without pointer position cannot snap touchpad to origin");
        Check(mapper.TryApplyRelativeDelta(10, 0, 1, out int resumedX, out int resumedY) && resumedX > rx && resumedY == ry,
            "Next gesture resumes from the last local pointer position");
        mapper.ResetPointer();
        Check(!mapper.TrySyncRemotePointer(absent), "Missing metadata cannot seed pointer on a fresh session");
        Check(!mapper.TrySyncRemotePointer(absent with { Type = RemotePointerType.HostManaged }), "Host-managed zero position is not authoritative");
        Check(mapper.TrySyncRemotePointer(p1!) && mapper.CursorNormalizedX > 0, "Valid initial remote cursor seeds fresh session");
        Check(mapper.TrySyncRemotePointer(p1! with { X = 0, Y = 0 }), "A real visible cursor at origin is valid before local ownership");
        Check(!mapper.TrySyncRemotePointer(p1! with { X = -1 }), "Out of bounds metadata does not clamp to origin");
        Check(mapper.TryViewToNormalized(1000, 700, true, out int directX, out int directY) &&
            !mapper.TrySyncRemotePointer(p1!) && mapper.CursorNormalizedX == directX && mapper.CursorNormalizedY == directY,
            "Direct touch also retains ownership across delayed metadata");
        mapper.ApplyScaleAndPan(2.0f, 1152f, 720f, 50f, -30f);
        Check(Math.Abs(mapper.Zoom - 2.0f) < 0.01f, "Zoom applied");
        mapper.ResetTransform();
        Check(Math.Abs(mapper.Zoom - 1.0f) < 0.01f && mapper.PanX == 0f && mapper.PanY == 0f, "ResetTransform restores 1x centered view");

        // Damped pinch scale: close fingers (60px -> 260px over 20 steps) stays controllable (~1.7x), not 4.0x
        float accumZoom = 1f;
        for (int step = 0; step < 20; step++)
            accumZoom *= ViewportMapper.ComputePinchScale(60f + step * 10f, 70f + step * 10f, 220f);
        Check(accumZoom > 1.5f && accumZoom < 2.0f, $"Damped pinch stays controllable ({accumZoom:0.00}x)");
        for (int step = 19; step >= 0; step--)
            accumZoom *= ViewportMapper.ComputePinchScale(70f + step * 10f, 60f + step * 10f, 220f);
        Check(Math.Abs(accumZoom - 1.0f) < 0.01f, "Pinching out and back returns to 1.0x");
        Check(ViewportMapper.ComputePinchScale(0f, 300f, 220f) == 1f, "Invalid prevDist returns 1.0x");
        Check(ViewportMapper.ComputePinchScale(10f, 5000f, 220f) <= 1.18f, "Single-frame spike is clamped");

        foreach (var size in new[] { (2400, 1080), (2304, 1440) })
        {
            mapper.SetViewSize(size.Item1, size.Item2);
            foreach (var mode in Enum.GetValues<ViewportDisplayMode>())
            {
                mapper.SetDisplayMode(mode);
                mapper.TryGetFittedRect(out left, out top, out width, out height);
                Check(mode switch
                {
                    ViewportDisplayMode.Fit => width <= size.Item1 + 1 && height <= size.Item2 + 1,
                    ViewportDisplayMode.Fill => width >= size.Item1 - 1 && height >= size.Item2 - 1,
                    _ => width == 1920 && height == 1080
                }, $"{mode} baseline at {size}");
                float focusX = size.Item1 / 2f, focusY = size.Item2 / 2f;
                mapper.TryViewToNormalized(focusX, focusY, true, out int beforeX, out int beforeY);
                mapper.ApplyScaleAndPan(2, focusX, focusY, 0, 0);
                mapper.TryViewToNormalized(focusX, focusY, true, out int afterX, out int afterY);
                Check(Math.Abs(beforeX - afterX) < 40 && Math.Abs(beforeY - afterY) < 40, "Centered zoom retains focus");
                mapper.ApplyScaleAndPan(1, focusX, focusY, 100000, -100000);
                mapper.TryGetFittedRect(out left, out top, out width, out height);
                Check(width <= size.Item1 || left <= 0.01f && left + width >= size.Item1 - 0.01f, "Horizontal pan stays bounded");
                Check(height <= size.Item2 || top <= 0.01f && top + height >= size.Item2 - 0.01f, "Vertical pan stays bounded");
                mapper.TryNormalizedToView(20000, 30000, out float vx, out float vy);
                mapper.TryViewToNormalized(vx, vy, true, out int roundX, out int roundY);
                Check(Math.Abs(roundX - 20000) <= 1 && Math.Abs(roundY - 30000) <= 1, "Coordinates round-trip in every mode");
                mapper.ResetTransform();
                Check(mapper.DisplayMode == mode && mapper.Zoom == 1 && mapper.PanX == 0 && mapper.PanY == 0, "Reset retains display mode");
            }
        }
        var gesture = new TouchGestureState();
        gesture.BeginDirect();
        Check(gesture.EnterMultiplePointers() && !gesture.DirectButtonDown && gesture.MultiplePointers, "Second finger releases direct button");
        Check(!gesture.EnterMultiplePointers() && !gesture.ReleaseDirect(), "Multiple pointer moves never repeat button release");
        gesture.Reset();
        Check(!gesture.MultiplePointers && !gesture.DirectButtonDown, "Cancel resets multi-touch state");
        gesture.BeginDirect();
        Check(gesture.ReleaseDirect() && !gesture.ReleaseDirect(), "Single finger releases exactly once");
        gesture.BeginDirect();
        gesture.Reset();
        Check(!gesture.DirectButtonDown, "Lifecycle reset clears button ownership");

        // Direct pending tap, drag, long press and multi-touch cancellation (no stray left click)
        gesture.BeginDirectPending();
        Check(gesture.ConsumeDirectTap() && !gesture.ConsumeDirectTap(), "Direct tap consumes once on release");
        gesture.BeginDirectPending();
        Check(gesture.CommitDirectDrag() && gesture.DirectButtonDown && !gesture.ConsumeDirectTap(), "Direct drag commits left button and clears pending tap");
        Check(gesture.ReleaseDirect() && !gesture.DirectButtonDown, "Direct drag releases left button");
        gesture.BeginDirectPending();
        Check(!gesture.EnterMultiplePointers() && !gesture.ConsumeDirectTap(), "Second finger cancels direct pending tap without stray left click");
        gesture.Reset();
        gesture.BeginDirectPending();
        Check(gesture.TryFireLongPress() && gesture.LongPressFired && !gesture.TryFireLongPress(), "Long press fires once");
        Check(!gesture.CommitDirectDrag() && !gesture.ConsumeDirectTap(), "Fired long press suppresses drag and tap");
        gesture.Reset();

        // Two-finger / press-and-tap right click (either finger lifting first, relaxed window & slop)
        gesture.EnterMultiplePointers();
        gesture.BeginPair(true, 450, (0, 0), (100, 0));
        Check(!gesture.MovePair((10, 0), (92, 0), 8), "Moderate paired jitter within pair slop does not zoom");
        Check(gesture.EndPair(780, (10, 0), (92, 0), 8), "Two-finger tap within 400ms and pair slop emits right click regardless of lift order");
        Check(gesture.MultiplePointers && !gesture.EndPair(790, (0, 0), (100, 0), 8),
            "Pair stays consumed until all fingers lift and never emits a second click");
        gesture.BeginPair(true, 450, (0, 0), (100, 0));
        Check(gesture.MovePair((0, 0), (115, 0), 8) && gesture.MovePair((0, 0), (100, 0), 8),
            "Deliberate movement commits to pinch even when fingers return to their starting positions");
        Check(!gesture.EndPair(530, (0, 0), (100, 0), 8), "Pinch release never clicks");
        gesture.BeginPair(true, 450, (0, 0), (100, 0));
        Check(!gesture.EndPair(851, (0, 0), (100, 0), 8), "Holding both fingers past pair tap window does not click");
        gesture.BeginPair(true, 450, (0, 0), (100, 0));
        Check(!gesture.EndPair(530, (0, 0), (115, 0), 8), "Movement first reported on release does not click");
        gesture.BeginPair(false, 100, (0, 0), (100, 0));
        Check(gesture.MovePair((0, 0), (101, 0), 8), "Ineligible two-finger gestures start pinching immediately");
        gesture.BeginPair(true, 450, (0, 0), (100, 0));
        gesture.Reset();
        Check(!gesture.EndPair(530, (0, 0), (100, 0), 8), "Reset cancels the pending right click");
        gesture.EnterMultiplePointers();
        gesture.BeginPair(true, 100, (0, 0), (100, 0));
        Check(gesture.EndPair(180, (0, 0), (100, 0), 8),
            "Quick two-finger tap emits right click without long press");

        // Touchpad wheel scroll keeps sub-step movement, follows natural scrolling and bounds each emit.
        var touchpadScroll = new TouchpadScrollState();
        Check(touchpadScroll.Accumulate(0, 5, 100) == (0, 0), "Small scroll movement waits");
        Check(touchpadScroll.Accumulate(0, 95, 100) == (0, 120), "Dragging down scrolls up by a wheel notch");
        Check(touchpadScroll.Accumulate(100, 0, 100) == (-120, 0), "Dragging right scrolls left");
        Check(touchpadScroll.Accumulate(float.NaN, 10, 100) == (0, 0) &&
              touchpadScroll.Accumulate(0, 10, 0) == (0, 0), "Invalid scroll input ignored");
        for (int i = 0; i < 100; i++)
        {
            var burst = touchpadScroll.Accumulate(0, 1000, 100);
            Check(Math.Abs(burst.WheelY) <= TouchpadScrollState.MaximumStep, "Scroll emit is bounded");
        }
        touchpadScroll.Reset();
        Check(touchpadScroll.Accumulate(0, 10, 100) == (0, 0) &&
              touchpadScroll.Accumulate(0, 90, 100) == (0, 120), "Partial scroll movement accumulates");
        touchpadScroll.Reset();
        Check(touchpadScroll.Accumulate(0, 10, 100) == (0, 0), "Reset drops partial scroll movement");

        // 4. AndroidPipelineTelemetry
        var telemetry = new AndroidPipelineTelemetry();
        telemetry.RecordReceived(1920, 1080, 1);
        telemetry.RecordRtt(4.2);
        telemetry.RecordDecodedAndPresented(3.5, "c2.exynos.h264.decoder");
        var snap = telemetry.Sample();
        Check(snap.TotalReceived == 1 && snap.TotalPresented == 1 && snap.VideoWidth == 1920 && snap.RttMs > 0, "Telemetry records metrics");
        string hud = telemetry.FormatHud();
        Check(hud.Contains("1920x1080") && hud.Contains("FPS") && hud.Contains("RTT") && hud.Contains("c2.exynos.h264.decoder"),
            "HUD string includes resolution, FPS, RTT and active codec");
        Check(!hud.Contains("Sub ") && !hud.Contains("Dec ") && !hud.Contains("Q:") && !hud.Contains("Drop:") && !hud.Contains("Heap") && !hud.Contains("GC:"),
            "HUD string hides internal sub/dec/q/drop and heap/gc metrics");
        Check(new RelaxDesk.Core.Connection.SessionPaths(RelaxDesk.Core.Connection.SessionPath.DirectQuic, RelaxDesk.Core.Connection.SessionPath.DirectQuic)
            { VideoFamily = System.Net.Sockets.AddressFamily.InterNetwork, ControlFamily = System.Net.Sockets.AddressFamily.InterNetwork }
            .CompactActivePaths() == "IPv4 QUIC", "Single active path is simplified");
        Check(new RelaxDesk.Core.Connection.SessionPaths(RelaxDesk.Core.Connection.SessionPath.PeerQuic, RelaxDesk.Core.Connection.SessionPath.Relay)
            { VideoFamily = System.Net.Sockets.AddressFamily.InterNetworkV6, ControlFamily = System.Net.Sockets.AddressFamily.InterNetwork }
            .CompactActivePaths() == "IPv6 P2P QUIC + IPv4 Relay WSS", "Multiple active paths are all displayed");

        var clock = new SampleClock();
        var polled = new AndroidPipelineTelemetry(clock);
        for (int i = 0; i < 3; i++)
        {
            polled.RecordReceived(640, 360, 1);
            clock.Advance();
            _ = polled.Sample();
        }
        Check(Math.Abs(polled.Sample().ReceiveFps - 10) < 0.01, "Frequent HUD/perf sampling does not starve the FPS window");
        polled.RecordQueueDepth(0);
        Check(polled.Sample().QueueDepth == 0, "Queue gauge becomes empty after the final frame is dequeued");
        var counted = new BoundedAvcQueue(2, onFrameDropped: polled.RecordDrop);
        counted.TryEnqueue(Frame(1, true), out _);
        counted.TryEnqueue(Frame(2), out _);
        counted.TryEnqueue(Frame(3), out _);
        Check(polled.Sample().TotalDropped == 3 && counted.TotalDropped == 3, "Overflow accounts for two queued frames plus incoming dependent frame");
        counted.TryEnqueue(Frame(4, true), out _);
        counted.RequestRecovery();
        Check(polled.Sample().TotalDropped == 4, "Explicit recovery counts the queued frame it discards");

        var traffic = new NetworkTrafficRate();
        Check(traffic.Sample(20_000, 2_000, 100) is null, "First traffic sample establishes a baseline");
        Check(traffic.Sample(23_000, 2_750, 600) == (48.0, 12.0),
            "Traffic rates use actual elapsed time and keep download and upload distinct");
        Check(traffic.Sample(23_000, 2_750, 1600) == (0.0, 0.0), "Idle counters report zero");
        Check(traffic.Sample(100, 100, 2600) is null, "Counter rollback restarts the baseline");
        Check(traffic.Sample(-1, 100, 3600) is null, "Unsupported counters cannot produce a rate");
        Check(traffic.Sample(10_000, 1_000, 4600) is null, "Supported counters after a gap start a fresh window");
        traffic.Reset();
        Check(traffic.Sample(20_000, 2_000, 5600) is null, "Resuming measurement skips hidden or background traffic");
        Check(NetworkTrafficRate.Format(96, false) == "96 kb/s" &&
              NetworkTrafficRate.Format(96, true) == "12 KB/s", "Display conversion uses eight bits per byte");
        Check(NetworkTrafficRate.Format(8_000, false) == "8 Mb/s" &&
              NetworkTrafficRate.Format(8_000, true) == "1 MB/s", "Display scales to megabits or megabytes");

        return checks;
    }

    sealed class SampleClock : TimeProvider
    {
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance() => ticks += TimeSpan.TicksPerMillisecond * 100;
    }

    static byte[] BuildMetadata(int version, int x, int y, bool visible, uint type, int w, int h, int pitch, int hx, int hy, byte[] pointerPayload)
    {
        byte[] data = new byte[64 + pointerPayload.Length];
        ReadOnlySpan<int> fields = [version, 0, 0, pointerPayload.Length, x, y, visible ? 1 : 0, (int)type, w, h, pitch, hx, hy, 1];
        for (int i = 0; i < fields.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4), fields[i]);
        pointerPayload.CopyTo(data, 64);
        return data;
    }
}
