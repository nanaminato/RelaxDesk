using System.Runtime.InteropServices;
using RelaxDesk.Core;

namespace RelaxDesk.Windows;

public sealed class PointerSyncTracker
{
    [StructLayout(LayoutKind.Sequential)]
    struct CursorPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct CursorInfo
    {
        public int Size;
        public uint Flags;
        public nint Cursor;
        public CursorPoint ScreenPosition;
    }

    const uint CursorShowing = 0x00000001;

    [DllImport("user32.dll")]
    static extern bool GetCursorInfo(ref CursorInfo info);

    readonly Func<bool> globalCursorShowing;
    bool initialized;
    long lastGeneration = -1;
    RemoteCursorMode lastMode = RemoteCursorMode.Default;
    uint lastType;
    int lastWidth, lastHeight, lastPitch, lastHotspotX, lastHotspotY;
    byte[] lastRawShape = [];
    RemotePointerUpdate? cachedShapeUpdate;

    public PointerSyncTracker(Func<bool>? isGlobalCursorShowing = null)
    {
        globalCursorShowing = isGlobalCursorShowing ?? QueryGlobalCursorShowing;
    }

    public static bool QueryGlobalCursorShowing()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        return !GetCursorInfo(ref info) || (info.Flags & CursorShowing) != 0;
    }

    public void Invalidate() => initialized = false;

    public RemotePointerUpdate? ResetToDefault(long displayGeneration)
    {
        if (initialized && lastGeneration == displayGeneration && lastMode == RemoteCursorMode.Default)
            return null;
        initialized = true;
        lastGeneration = displayGeneration;
        lastMode = RemoteCursorMode.Default;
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

        if (!globalCursorShowing())
            return TransitionSimple(RemoteCursorMode.Hidden, displayGeneration);

        // Global cursor is visible on Windows, so DXGI reported PointerVisible == false
        // either before initial cursor observation on this output or while the physical
        // cursor sits on another monitor in a multi-monitor setup. Keep the active visible
        // cursor on this display instead of falsely hiding the Viewer's local cursor.
        if (initialized && lastGeneration == displayGeneration && lastMode is RemoteCursorMode.Shape or RemoteCursorMode.Default)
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

    RemotePointerUpdate? TransitionSimple(RemoteCursorMode mode, long displayGeneration)
    {
        if (initialized && lastGeneration == displayGeneration && lastMode == mode)
            return null;
        initialized = true;
        lastGeneration = displayGeneration;
        lastMode = mode;
        return new RemotePointerUpdate(mode, DisplayGeneration: displayGeneration);
    }

    RemotePointerUpdate? TransitionShape(CaptureMetadata metadata, long displayGeneration)
    {
        int width = (int)metadata.PointerWidth;
        int height = (int)metadata.PointerHeight;
        int pitch = (int)metadata.PointerPitch;
        bool sameShape = cachedShapeUpdate is not null &&
            lastType == metadata.PointerType &&
            lastWidth == width &&
            lastHeight == height &&
            lastPitch == pitch &&
            lastHotspotX == metadata.HotspotX &&
            lastHotspotY == metadata.HotspotY &&
            (ReferenceEquals(lastRawShape, metadata.PointerShape) ||
             lastRawShape.AsSpan().SequenceEqual(metadata.PointerShape));

        if (sameShape)
        {
            if (initialized && lastGeneration == displayGeneration && lastMode == RemoteCursorMode.Shape)
                return null;
            initialized = true;
            lastGeneration = displayGeneration;
            lastMode = RemoteCursorMode.Shape;
            return cachedShapeUpdate!.DisplayGeneration == displayGeneration
                ? cachedShapeUpdate
                : (cachedShapeUpdate = cachedShapeUpdate with { DisplayGeneration = displayGeneration });
        }

        if (!PointerProtocol.TryCreateShape(metadata.PointerType, width, height, pitch,
            metadata.HotspotX, metadata.HotspotY, metadata.PointerShape, displayGeneration, out var update))
        {
            return ResetToDefault(displayGeneration);
        }

        initialized = true;
        lastGeneration = displayGeneration;
        lastMode = RemoteCursorMode.Shape;
        lastType = metadata.PointerType;
        lastWidth = width;
        lastHeight = height;
        lastPitch = pitch;
        lastHotspotX = metadata.HotspotX;
        lastHotspotY = metadata.HotspotY;
        lastRawShape = metadata.PointerShape;
        cachedShapeUpdate = update;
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
