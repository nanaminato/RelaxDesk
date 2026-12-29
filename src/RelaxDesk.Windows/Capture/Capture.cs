using System.Diagnostics;
using RelaxDesk.Windows.Display;
using RelaxDesk.Windows.Interop;
using RelaxDesk.Windows.Input;
using RelaxDesk.Windows.Session;

namespace RelaxDesk.Windows.Capture;

public enum CaptureChangeKind { DesktopChanged, PointerOnly, Unchanged, Unknown }

public record CaptureMetadata(long Timestamp, uint Accumulated, byte[] DirtyRectangles, byte[] MoveRectangles,
    int PointerX, int PointerY, bool PointerVisible, uint PointerType, uint PointerWidth, uint PointerHeight,
    uint PointerPitch, int HotspotX, int HotspotY, byte[] PointerShape)
{
    // DXGI defines shape types 1, 2 and 4. Existing metadata readers already
    // accept 3 and ignore the shape when its payload is empty.
    public const uint HostManagedPointer = 3;
    public bool UsesHostPointer => PointerType == HostManagedPointer || PointerShape.Length != 0;

    public CaptureChangeKind Classify(long previousDesktopTimestamp) =>
        DirtyRectangles.Length != 0 || MoveRectangles.Length != 0 ||
        (Timestamp != 0 && Timestamp != previousDesktopTimestamp) || Accumulated > 1
            ? CaptureChangeKind.DesktopChanged
            : Timestamp != 0 && Timestamp == previousDesktopTimestamp && Accumulated == 0
                ? CaptureChangeKind.PointerOnly
                : Timestamp == 0 && Accumulated == 0
                    ? CaptureChangeKind.Unchanged
                    : CaptureChangeKind.Unknown;
}

// A GPU frame is borrowed until the backend's next Capture/Dispose. Re-query
// CachedFrame to revalidate an unchanged owned image after timeout. Encode synchronously.
public sealed record CapturedFrame(int Width, int Height, byte[]? Bgra, CaptureMetadata Metadata, ulong CopyPixels = 0);

public interface ICaptureBackend : IDisposable
{
    string Name { get; }
    CapturedFrame? Capture(int timeoutMilliseconds = 100);
    CapturedFrame? CachedFrame()=>null;
    byte[] ReadPixels(CapturedFrame frame);
}

public sealed class GdiCaptureBackend : ICaptureBackend
{
    private readonly Desktop _desktop;
    private CapturedFrame? _cached;
    public GdiCaptureBackend(WindowsDisplaySelection? selection=null)=>_desktop=new(selection);
    public string Name => "gdi";
    public CapturedFrame? Capture(int timeoutMilliseconds = 100)
    {
        byte[] pixels = _desktop.Capture(includePointer: false);
        int width = _desktop.Width, height = _desktop.Height;
        if (_cached is { Bgra: { } previous } && _cached.Width == width && _cached.Height == height &&
            pixels.AsSpan().SequenceEqual(previous))
            return null;
        return _cached = new(width, height, pixels,
            new(Stopwatch.GetTimestamp(), 1, [], [], 0, 0, false, 0, 0, 0, 0, 0, 0, []));
    }
    public CapturedFrame? CachedFrame() => _cached;
    public byte[] ReadPixels(CapturedFrame frame) => frame.Bgra ?? throw new InvalidOperationException("No GDI pixels");
    public void Dispose() { _cached = null; _desktop.Dispose(); }
}

public sealed class DxgiCaptureBackend : ICaptureBackend
{
    private CapturedFrame? _cached;
    private byte[]? _cachedReadback;
    private byte[]? _pointerShape;
    private readonly bool _reusePointerShape;
    private uint _frameRateHint;
    private bool _captureCopyMetricsAvailable = true;
    private bool? _usesWindowsGraphicsCapture;
    private WindowsCursorShape? _windowsCursor;

    private sealed class Context : ThreadOwned
    {
        public Context(string? device) {if(device is null)NativeMethods.Check(NativeMethods.rd_capture_create(out Handle));else NativeMethods.Check(NativeMethods.rd_capture_create_display(device,out Handle));}
        internal nint Value { get { Verify(); return Handle; } }
        protected override void Destroy(nint handle) => NativeMethods.rd_capture_destroy(handle);
    }

    private readonly Context _context;
    private readonly ServiceDesktopWorker.SecureCaptureScope? _secure;
    private void EnsureAccess()
    {
        if (_secure is null) WindowsSessionAccess.EnsureAllowed();
        else _secure.Ensure();
    }

    public DxgiCaptureBackend(string? device=null, bool reusePointerShape=false) : this(device, reusePointerShape, null) { }

    internal DxgiCaptureBackend(string? device, bool reusePointerShape, ServiceDesktopWorker.SecureCaptureScope? secure)
    {
        _secure = secure;
        if (_secure is null) WindowsDesktopSwitch.SyncThreadToInputDesktop();
        EnsureAccess();
        _context = new(device);
        _reusePointerShape = reusePointerShape;
    }
    internal nint NativeContext => _context.Value;
    public string Name => "dxgi";
    public string ColorStatus { get { NativeMethods.Check(NativeMethods.rd_capture_color_status(_context.Value, out var json)); return System.Runtime.InteropServices.Marshal.PtrToStringUTF8(json) ?? "{}"; } }
    private bool _retainHdr;
    public bool RetainHdr(bool requested)
    {
        if (requested == _retainHdr || !UsesWindowsGraphicsCapture) return _retainHdr;
        try { _retainHdr = NativeMethods.rd_capture_retain_hdr(_context.Value, requested ? 1 : 0) == 0; }
        catch (EntryPointNotFoundException) { _retainHdr = false; }
        return _retainHdr;
    }

    public bool UsesWindowsGraphicsCapture => _usesWindowsGraphicsCapture ??=
        ColorStatus.Contains("\"capture_api\":\"Windows.Graphics.Capture\"", StringComparison.Ordinal);

    public void SetFrameRateHint(int framesPerSecond)
    {
        uint hint = framesPerSecond >= 60 ? (uint)framesPerSecond : 0;
        if (hint == _frameRateHint) return;
        NativeMethods.Check(NativeMethods.rd_capture_set_frame_rate(_context.Value, hint));
        _frameRateHint = hint;
    }

    public CaptureMetadata? SampleWgcPointer()
    {
        WindowsSessionAccess.EnsureAllowed();
        if (_cached is null) return null;
        if (_cached.Metadata.PointerType == CaptureMetadata.HostManagedPointer) return _cached.Metadata;
        return (_windowsCursor ??= new()).Sample();
    }

    private byte[] Blob(uint kind, byte[]? previous = null)
    {
        NativeMethods.Check(NativeMethods.rd_capture_blob(_context.Value, kind, out var data, out var bytes));
        return NativeMethods.Copy(data, bytes, previous);
    }
    public CapturedFrame? Capture(int timeoutMilliseconds = 100)
    {
        if (_secure is null) WindowsDesktopSwitch.SyncThreadToInputDesktop();
        EnsureAccess();
        int hr = NativeMethods.rd_capture_next(_context.Value, checked((uint)timeoutMilliseconds), out var info);
        try{NativeMethods.Check(hr);}catch{_cached=null;_cachedReadback=null;throw;}
        if (hr == 1) return null;
        _cached=null;
        _cachedReadback = null;
        if (_secure is not null) _secure.Ensure();
        // The Host treats these buffers as read-only until it serializes them.
        byte[] shape = Blob(2, _pointerShape);
        if (_reusePointerShape) _pointerShape = shape;
        var metadata = new CaptureMetadata(info.Timestamp, info.Accumulated, Blob(0), Blob(1), info.PointerX, info.PointerY,
            info.PointerVisible != 0 && shape.Length != 0, info.PointerType, info.PointerWidth, info.PointerHeight, info.PointerPitch,
            info.HotspotX, info.HotspotY, shape);
        ulong copyPixels = 0;
        if (_captureCopyMetricsAvailable)
        {
            try { NativeMethods.Check(NativeMethods.rd_capture_copy_pixels(_context.Value, out copyPixels)); }
            catch (EntryPointNotFoundException) { _captureCopyMetricsAvailable = false; }
        }
        return _cached=new(checked((int)info.Width), checked((int)info.Height), null, metadata, copyPixels);
    }
    // rd_capture_next retains its owned texture on WAIT_TIMEOUT; access/device errors
    // invalidate this cache. No borrowed duplication resource escapes the native call.
    public CapturedFrame? CachedFrame(){EnsureAccess();_=_context.Value;return _cached is { CopyPixels: > 0 } ? _cached with { CopyPixels = 0 } : _cached;}
    public byte[] ReadPixels(CapturedFrame frame)
    {
        byte[] pixels = new byte[checked(frame.Width * frame.Height * 4)];
        ReadPixels(frame, pixels);
        return pixels;
    }

    public void ReadPixels(CapturedFrame frame, byte[] destination)
    {
        if (destination.Length != checked(frame.Width * frame.Height * 4))
            throw new ArgumentException("Unexpected capture buffer length", nameof(destination));
        _secure?.Ensure();
        NativeMethods.Check(NativeMethods.rd_capture_pixels(_context.Value, destination, (uint)destination.Length));
        _secure?.Ensure();
    }

    internal bool ReadPixelsForReuse(CapturedFrame frame, byte[] destination)
    {
        _ = _context.Value;
        // This buffer is private to the capture consumer and read-only between captures.
        bool currentFrame = ReferenceEquals(frame.Metadata, _cached?.Metadata);
        if (currentFrame && ReferenceEquals(_cachedReadback, destination)) return true;
        ReadPixels(frame, destination);
        if (currentFrame) _cachedReadback = destination;
        return false;
    }

    public void Dispose(){_cached=null;_cachedReadback=null;_pointerShape=null;_context.Dispose();}
}

public static class CaptureFrameRefresh
{
    public static CapturedFrame? Read(ICaptureBackend capture, bool requested, int normalWaitMilliseconds = 100)
    {
        if (!requested) return capture.Capture(normalWaitMilliseconds);
        // A refresh can encode the last owned image, but give any ready frame priority.
        return capture.Capture(0) ?? capture.CachedFrame() ?? capture.Capture();
    }

    public static byte[] ReadPixels(ICaptureBackend capture, CapturedFrame frame, ref byte[]? readbackBuffer) =>
        ReadPixels(capture, frame, ref readbackBuffer, out _);

    public static byte[] ReadPixels(ICaptureBackend capture, CapturedFrame frame, ref byte[]? readbackBuffer, out bool reusedReadback)
    {
        reusedReadback = false;
        if (frame.Bgra is { } pixels) return pixels;
        if (capture is not DxgiCaptureBackend dxgi) return capture.ReadPixels(frame);
        int length = checked(frame.Width * frame.Height * 4);
        if (readbackBuffer?.Length != length) readbackBuffer = new byte[length];
        reusedReadback = dxgi.ReadPixelsForReuse(frame, readbackBuffer);
        return readbackBuffer;
    }
}
