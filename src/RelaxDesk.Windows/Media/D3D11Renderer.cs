using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Interop;

namespace RelaxDesk.Windows.Media;

[StructLayout(LayoutKind.Sequential)]
public struct DecodeTiming
{
    public double SubmitMs, OutputMs, ConversionMs, ReadbackMs, TotalMs;
    public ulong ReadbackBytes;
}
[StructLayout(LayoutKind.Sequential)]
public struct RenderTiming
{
    public double DrawMs, PresentMs;
    public ulong Presents, Skipped, Resizes, CursorUploadBytes, FullFrameReadbackBytes, Hidden, Occluded, Busy;
}
[StructLayout(LayoutKind.Sequential)]
public struct NativeResources
{
    public long Captures, Encoders, Decoders, Frames, Renderers, Windows, Callbacks;
    public bool Empty => Captures == 0 && Encoders == 0 && Decoders == 0 && Frames == 0 && Renderers == 0 && Windows == 0 && Callbacks == 0;
}

public sealed class GpuVideoFrame : IDisposable
{
    private sealed class Context : ThreadOwned
    {
        public Context(nint handle) => Handle = handle;
        public nint Value { get { Verify(); return Handle; } }
        protected override void Destroy(nint handle) => NativeMethods.rd_gpu_frame_destroy(handle);
    }

    private readonly Context _context;
    internal GpuVideoFrame(nint handle) => _context = new(handle);
    internal nint NativeFrame => _context.Value;
    public void Dispose() => _context.Dispose();
}

public enum VideoScalingFilter { Automatic, Linear, NearestNeighbor }

// All D3D/DXGI work runs on the decoder's MTA worker, using the exact decoder Device.
// HWND creation/destruction stays on the WPF thread and brackets this object's lifetime.
public sealed class D3D11Renderer : IDisposable
{
    private sealed class Context : ThreadOwned
    {
        public Context(GpuVideoFrame frame, nint hwnd) => NativeMethods.Check(NativeMethods.rd_renderer_create(frame.NativeFrame, hwnd, out Handle));
        public nint Value { get { Verify(); return Handle; } }
        protected override void Destroy(nint handle) => NativeMethods.rd_renderer_destroy(handle);
    }

    private readonly Context _context;
    private static readonly byte[] HiddenPointerMetadata = CaptureMetadataCodec.Encode(new CaptureMetadata(0, 0, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []));
    public RenderTiming Timing { get; private set; }
    public bool OutputBlocked { get; private set; }
    public string Diagnostics() {NativeMethods.Check(NativeMethods.rd_renderer_diagnostics(_context.Value,out var json));return Marshal.PtrToStringUTF8(json)??"{}";}
    public D3D11Renderer(GpuVideoFrame frame, nint hwnd) => _context = new(frame, hwnd);
    internal bool InputMarker(GpuVideoFrame? frame, out uint bits)
    {
        int hr = NativeMethods.rd_renderer_input_marker(_context.Value, frame?.NativeFrame ?? 0, out bits);
        NativeMethods.Check(hr);
        return hr == 0;
    }

    internal float[] ReadHdrRampForTest(GpuVideoFrame frame)
    {
        int result = NativeMethods.rd_renderer_draw(_context.Value, frame.NativeFrame, HiddenPointerMetadata, (uint)HiddenPointerMetadata.Length);
        NativeMethods.Check(result);
        if (result != 0) throw new IOException("HDR output blocked before ramp test");
        var levels = new float[5];
        NativeMethods.Check(NativeMethods.rd_renderer_hdr_ramp(_context.Value, levels, (uint)levels.Length));
        return levels;
    }

    public void SetOptions(bool verticalSync, VideoScalingFilter scalingFilter) =>
        NativeMethods.Check(NativeMethods.rd_renderer_set_options(_context.Value, verticalSync ? 1 : 0, (int)scalingFilter));

    public void SetSourceRegion(DisplayBounds? region) =>
        NativeMethods.Check(NativeMethods.rd_renderer_set_source(_context.Value,
            region?.X ?? 0, region?.Y ?? 0, region?.Width ?? 0, region?.Height ?? 0));

    public bool Present(GpuVideoFrame frame, byte[] metadata,ViewportOptions? viewport=null, bool showPointer=true, bool systemPointer=false)
    {
        if (!showPointer || systemPointer) metadata = HiddenPointerMetadata;
        if(viewport is not null)NativeMethods.Check(NativeMethods.rd_renderer_set_view(_context.Value,viewport.Zoom,viewport.PanX,viewport.PanY));
        int hr = NativeMethods.rd_renderer_draw(_context.Value, frame.NativeFrame, metadata, (uint)metadata.Length);
        NativeMethods.Check(hr);
        hr = NativeMethods.rd_renderer_present(_context.Value, out var timing);
        Timing = timing; NativeMethods.Check(hr); OutputBlocked=hr!=0;return !OutputBlocked;
    }
    // Only called on the renderer thread during transport teardown, before releasing the
    // retained surface. Redraw without presenting: the swap chain has already flipped.
    public byte[]? Snapshot(GpuVideoFrame frame, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 16_777_216) return null;
        // Present can still own the swap-chain slot. Bound the retry to the render
        // worker and stop if the window stays hidden or the device stays busy.
        long started = Environment.TickCount64;
        while (true)
        {
            int result = NativeMethods.rd_renderer_draw(_context.Value, frame.NativeFrame, HiddenPointerMetadata, (uint)HiddenPointerMetadata.Length);
            NativeMethods.Check(result);
            if (result == 0) break;
            if (Environment.TickCount64 - started >= 40) return null;
            Thread.Sleep(4);
        }
        byte[] output = new byte[width * height * 4];
        NativeMethods.Check(NativeMethods.rd_renderer_read_frame(_context.Value, output, (uint)output.Length));
        return output;
    }

    public byte[] DrawAndReadBackbufferForTest(GpuVideoFrame frame, int clientWidth, int clientHeight, ViewportOptions? viewport, out double steadyDrawMs)
    {
        if (viewport is not null) NativeMethods.Check(NativeMethods.rd_renderer_set_view(_context.Value, viewport.Zoom, viewport.PanX, viewport.PanY));
        int hr = NativeMethods.rd_renderer_draw(_context.Value, frame.NativeFrame, HiddenPointerMetadata, (uint)HiddenPointerMetadata.Length);
        NativeMethods.Check(hr);
        if (hr != 0) throw new InvalidOperationException("Renderer window hidden/occluded before backbuffer test read");
        long drawStart = System.Diagnostics.Stopwatch.GetTimestamp();
        hr = NativeMethods.rd_renderer_draw(_context.Value, frame.NativeFrame, HiddenPointerMetadata, (uint)HiddenPointerMetadata.Length);
        steadyDrawMs = System.Diagnostics.Stopwatch.GetElapsedTime(drawStart).TotalMilliseconds;
        NativeMethods.Check(hr);
        byte[] output = new byte[checked(clientWidth * clientHeight * 4)];
        NativeMethods.Check(NativeMethods.rd_renderer_read_frame(_context.Value, output, (uint)output.Length));
        return output;
    }
    public byte[] DrawAndReadBackbufferForTest(GpuVideoFrame frame, int clientWidth, int clientHeight, ViewportOptions? viewport = null) =>
        DrawAndReadBackbufferForTest(frame, clientWidth, clientHeight, viewport, out _);
    public void Dispose() => _context.Dispose();
}

public static class GraphicsDiagnostics
{
    public static string CaptureJson()
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return Task.Run(CaptureJson).GetAwaiter().GetResult();
        NativeMethods.CheckVersion(); NativeMethods.Check(NativeMethods.rd_capture_diagnostics(out var json));
        return Marshal.PtrToStringUTF8(json) ?? throw new InvalidDataException("No capture diagnostics");
    }
    public static string CodecCapabilitiesJson()
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return Task.Run(CodecCapabilitiesJson).GetAwaiter().GetResult();
        NativeMethods.CheckVersion(); NativeMethods.Check(NativeMethods.rd_codec_capabilities(out var json));
        return Marshal.PtrToStringUTF8(json) ?? throw new InvalidDataException("No codec capabilities diagnostics");
    }
    public static (byte[] Nv12, byte[] ReconstructedBgra) ColorConvertRoundtripForTest(byte[] sourceBgra, int width, int height, bool hardware, bool optimized)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return Task.Run(() => ColorConvertRoundtripForTest(sourceBgra, width, height, hardware, optimized)).GetAwaiter().GetResult();
        NativeMethods.CheckVersion();
        byte[] nv12 = new byte[checked(width * height * 3 / 2)];
        byte[] bgra = new byte[checked(width * height * 4)];
        NativeMethods.Check(NativeMethods.rd_color_convert_nv12_roundtrip(sourceBgra, (uint)width, (uint)height, hardware ? 1 : 0, optimized ? 1 : 0, nv12, (uint)nv12.Length, bgra, (uint)bgra.Length));
        return (nv12, bgra);
    }
    public static NativeResources Resources() { NativeMethods.rd_get_live_resources(out var resources); return resources; }
    public static nint CreateChildWindow(nint parent)
    { NativeMethods.CheckVersion(); NativeMethods.Check(NativeMethods.rd_window_create(parent, out var child)); return child; }
    public static void DestroyChildWindow(nint child) => NativeMethods.Check(NativeMethods.rd_window_destroy(child));
}
