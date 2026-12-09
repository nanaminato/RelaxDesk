using System.Runtime.InteropServices;
using RelaxDesk.Core.Input;

namespace RelaxDesk.Windows.Capture;

public sealed class PointerSyncTracker
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public uint Flags;
        public nint Cursor;
        public CursorPoint ScreenPosition;
    }

    private const uint CursorShowing = 0x00000001;

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    private readonly Func<bool> _globalCursorShowing;
    private bool _initialized;
    private long _lastGeneration = -1;
    private RemoteCursorMode _lastMode = RemoteCursorMode.Default;
    private uint _lastType;
    private int _lastWidth, _lastHeight, _lastPitch, _lastHotspotX, _lastHotspotY;
    private byte[] _lastRawShape = [];
    private RemotePointerUpdate? _cachedShapeUpdate;

    public PointerSyncTracker(Func<bool>? isGlobalCursorShowing = null)
    {
        _globalCursorShowing = isGlobalCursorShowing ?? QueryGlobalCursorShowing;
    }

    public static bool QueryGlobalCursorShowing()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        return !GetCursorInfo(ref info) || (info.Flags & CursorShowing) != 0;
    }

    public void Invalidate() => _initialized = false;

    public RemotePointerUpdate? ResetToDefault(long displayGeneration)
    {
        if (_initialized && _lastGeneration == displayGeneration && _lastMode == RemoteCursorMode.Default)
            return null;
        _initialized = true;
        _lastGeneration = displayGeneration;
        _lastMode = RemoteCursorMode.Default;
        return new RemotePointerUpdate(RemoteCursorMode.Default, DisplayGeneration: displayGeneration);
    }

    public RemotePointerUpdate? Observe(CaptureMetadata metadata, long displayGeneration, bool isDxgi)
    {
        if (metadata.PointerType == CaptureMetadata.HostManagedPointer)
            return TransitionSimple(RemoteCursorMode.HostManaged, displayGeneration);

        if (metadata.PointerVisible && metadata.PointerShape.Length != 0)
            return TransitionShape(metadata, displayGeneration);

        if (!isDxgi)
            return ResetToDefault(displayGeneration);

        if (!_globalCursorShowing())
            return TransitionSimple(RemoteCursorMode.Hidden, displayGeneration);

        // Global cursor is visible on Windows, so DXGI reported PointerVisible == false
        // either before initial cursor observation on this output or while the physical
        // cursor sits on another monitor in a multi-monitor setup. Keep the active visible
        // cursor on this display instead of falsely hiding the Viewer's local cursor.
        if (_initialized && _lastGeneration == displayGeneration && _lastMode is RemoteCursorMode.Shape or RemoteCursorMode.Default)
            return null;

        if (metadata.PointerShape.Length != 0)
            return TransitionShape(metadata, displayGeneration);

        return ResetToDefault(displayGeneration);
    }

    public RemotePointerUpdate? ObserveWgc(CaptureMetadata? sample, long displayGeneration) => sample switch
    {
        null => ResetToDefault(displayGeneration),
        { PointerType: CaptureMetadata.HostManagedPointer } => TransitionSimple(RemoteCursorMode.HostManaged, displayGeneration),
        { PointerVisible: false } => TransitionSimple(RemoteCursorMode.Hidden, displayGeneration),
        _ => TransitionShape(sample, displayGeneration)
    };

    private RemotePointerUpdate? TransitionSimple(RemoteCursorMode mode, long displayGeneration)
    {
        if (_initialized && _lastGeneration == displayGeneration && _lastMode == mode)
            return null;
        _initialized = true;
        _lastGeneration = displayGeneration;
        _lastMode = mode;
        return new RemotePointerUpdate(mode, DisplayGeneration: displayGeneration);
    }

    private RemotePointerUpdate? TransitionShape(CaptureMetadata metadata, long displayGeneration)
    {
        int width = (int)metadata.PointerWidth;
        int height = (int)metadata.PointerHeight;
        int pitch = (int)metadata.PointerPitch;
        bool sameShape = _cachedShapeUpdate is not null &&
            _lastType == metadata.PointerType &&
            _lastWidth == width &&
            _lastHeight == height &&
            _lastPitch == pitch &&
            _lastHotspotX == metadata.HotspotX &&
            _lastHotspotY == metadata.HotspotY &&
            (ReferenceEquals(_lastRawShape, metadata.PointerShape) ||
             _lastRawShape.AsSpan().SequenceEqual(metadata.PointerShape));

        if (sameShape)
        {
            if (_initialized && _lastGeneration == displayGeneration && _lastMode == RemoteCursorMode.Shape)
                return null;
            _initialized = true;
            _lastGeneration = displayGeneration;
            _lastMode = RemoteCursorMode.Shape;
            return _cachedShapeUpdate!.DisplayGeneration == displayGeneration
                ? _cachedShapeUpdate
                : (_cachedShapeUpdate = _cachedShapeUpdate with { DisplayGeneration = displayGeneration });
        }

        if (!PointerProtocol.TryCreateShape(metadata.PointerType, width, height, pitch,
            metadata.HotspotX, metadata.HotspotY, metadata.PointerShape, displayGeneration, out var update))
        {
            return ResetToDefault(displayGeneration);
        }

        _initialized = true;
        _lastGeneration = displayGeneration;
        _lastMode = RemoteCursorMode.Shape;
        _lastType = metadata.PointerType;
        _lastWidth = width;
        _lastHeight = height;
        _lastPitch = pitch;
        _lastHotspotX = metadata.HotspotX;
        _lastHotspotY = metadata.HotspotY;
        _lastRawShape = metadata.PointerShape;
        _cachedShapeUpdate = update;
        return update;
    }

    public static CaptureMetadata StripMetadata(CaptureMetadata metadata) =>
        metadata.PointerShape.Length == 0 && !metadata.PointerVisible && metadata.PointerType == 0
            ? metadata
            : metadata with
            {
                PointerVisible = false,
                PointerType = metadata.PointerType == CaptureMetadata.HostManagedPointer ? CaptureMetadata.HostManagedPointer : 0,
                PointerWidth = 0,
                PointerHeight = 0,
                PointerPitch = 0,
                HotspotX = 0,
                HotspotY = 0,
                PointerShape = []
            };
}
