using System.Runtime.InteropServices;
using RelaxDesk.Core.Display;
using RelaxDesk.Core.Input;
using RelaxDesk.Windows.Capture;
using RelaxDesk.Windows.Media;

namespace RelaxDesk.Windows.Viewer;

internal sealed class NativeVideoSurface(Action<Action> post, Action focusHost, Action<Exception> cursorError)
{
    private long _generation;
    internal long Generation => Volatile.Read(ref _generation);
    internal bool Matches(nint hwnd, long generation) => hwnd != 0 && Handle == hwnd && Generation == generation;
    internal nint Handle { get; private set; }
    public Action<int, bool, int, int>? Input;
    public Action<RemoteInput>? RichInput;
    public Action<int, int>? PointerMove;
    public Action? InputBacklogExceeded;
    public Action? InputFocusLost;
    public Action? InputCaptureLost;
    public Func<bool, Action?>? PreparePointerAction;
    public Func<int, nint, bool, bool>? LetWindowsHandleKey;
    public Func<int, int, bool>? LocalPointerOverlay;
    public Action? OverlayPointerPressed;
    public Action? RenderInvalidated;
    public Action? PointerRegionChanged;
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseTracking { public uint Size, Flags; public nint Window; public uint HoverTime; }
    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref MouseTracking tracking);

    private sealed record VideoSize(int Width,int Height);

    private VideoSize? _videoSize;
    private volatile bool _hostPointer;
    private RemoteCursorMode _syncedCursorMode = RemoteCursorMode.Default;
    private nint _syncedCursorHandle;
    private bool _usingSyncedCursor;
    private NativeSystemCursor? _systemCursor;
    private NativeSystemCursor? _desktopCursor;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    internal void ApplyDesktopCursor(RemoteCursorMode mode, CaptureMetadata? metadata, int remoteX, int remoteY)
    {
        if (Handle == 0) return;
        NativeSystemCursor? next = null;
        if (metadata is not null)
        {
            double dpi = GetDpiForWindow(Handle);
            if (dpi <= 0) dpi = 96;
            try
            {
                next = new NativeSystemCursor(metadata, Math.Clamp(dpi / remoteX, .25, 4), Math.Clamp(dpi / remoteY, .25, 4));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or OverflowException)
            {
                cursorError(error);
                mode = RemoteCursorMode.Default;
            }
        }
        SetSyncedCursor(true, mode, next?.Handle ?? 0);
        _desktopCursor?.Dispose();
        _desktopCursor = next;
    }

    internal void ClearDesktopCursor()
    {
        SetSyncedCursor(false);
        _desktopCursor?.Dispose();
        _desktopCursor = null;
    }
    private CaptureMetadata? _systemCursorShape;
    private bool _systemCursorVisible;
    private CaptureMetadata? _cursorMetadata;
    private static readonly nint ArrowCursor = LoadCursor(0, 32512);
    private ViewportOptions _viewport=new();
    public void SetViewport(ViewportOptions options){if(!options.Valid)throw new ArgumentException("Invalid viewport");Volatile.Write(ref _viewport,options);RenderInvalidated?.Invoke();}
    private nint _previousIme;
    private bool _keyboardOwned, _focusingKeyboard, _mouseTracking, _lastPointerInClient, _lastPointerOverOverlay;
    private Action<string[]>? _filesDropped;
    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(nint hwnd,bool accept);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)]
    private static extern uint DragQueryFile(nint drop,uint index,System.Text.StringBuilder? path,uint characters);
    [DllImport("shell32.dll")]
    private static extern void DragFinish(nint drop);
    internal void SetFilesDrop(Action<string[]>? handler){_filesDropped=handler;if(Handle!=0)DragAcceptFiles(Handle,handler is not null);}
    [DllImport("user32.dll")]
    private static extern nint GetFocus();
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern nint LoadCursor(nint instance, nint id);
    [DllImport("user32.dll")]
    private static extern nint GetCursor();
    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
    [DllImport("imm32.dll")]
    private static extern nint ImmAssociateContext(nint hwnd, nint context);
    [DllImport("imm32.dll")]
    private static extern uint ImmGetVirtualKey(nint hwnd);
    public void SetVideoSize(int width, int height) { Volatile.Write(ref _videoSize,new(width,height)); }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hwnd, out Rect rect);
    internal static (int Width, int Height) ClientSize(nint hwnd) =>
        GetClientRect(hwnd, out var rect) ? (rect.Right, rect.Bottom) : default;
    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern nint GetCapture();
    public void ReleaseInputCapture() { if (GetCapture() == Handle) ReleaseCapture(); }
    internal nint Create(nint parent)
    {
        if (Handle != 0) throw new InvalidOperationException("Video surface already attached");
        nint child = Handle = GraphicsDiagnostics.CreateChildWindow(parent);
        Interlocked.Increment(ref _generation);
        DragAcceptFiles(child, _filesDropped is not null);
        _previousIme = ImmAssociateContext(child, 0);
        return child;
    }

    internal void Destroy(nint hwnd) => Detach(hwnd, destroy: true);

    internal void Detach(nint hwnd, bool destroy)
    {
        if (hwnd == 0 || hwnd != Handle) return;
        Interlocked.Increment(ref _generation);
        ReleaseInputCapture();
        _pointerButtons.Clear();
        _mouseTracking = false;
        if (_usingSyncedCursor && _syncedCursorHandle != 0 && GetCursor() == _syncedCursorHandle) SetCursor(ArrowCursor);
        _desktopCursor?.Dispose(); _desktopCursor = null;
        _usingSyncedCursor = false; _syncedCursorMode = RemoteCursorMode.Default; _syncedCursorHandle = 0;
        ClearSystemCursor(); _systemCursorShape = null; _cursorMetadata = null; _systemCursorVisible = false; _hostPointer = false;
        _keyboardOwned = false;
        if (_previousIme != 0) { ImmAssociateContext(hwnd, _previousIme); _previousIme = 0; }
        Handle = 0;
        if (destroy) GraphicsDiagnostics.DestroyChildWindow(hwnd);
    }

    private void FocusRemoteKeyboard()
    {
        // Focusing the parent control while its child owns focus would send
        // WM_KILLFOCUS to the remote surface and
        // spuriously release held modifier keys (Ctrl/Shift/Alt) and mouse buttons
        // right before a click or multi-button chord.
        if (Handle == 0 || OwnsKeyboard) return;
        _focusingKeyboard = true;
        try
        {
            focusHost();
            SetFocus(Handle);
            _keyboardOwned = GetFocus() == Handle;
        }
        finally { _focusingKeyboard = false; }
    }
    internal void FocusInput() => FocusRemoteKeyboard();
    internal bool OwnsKeyboard => Handle != 0 && _keyboardOwned && GetFocus() == Handle;
    private readonly HashSet<int> _pointerButtons=[];
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X,Y; }
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd,ref Point point);
    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(nint hwnd,ref Point point);
    internal void SetHostPointer(bool value, CaptureMetadata? pointer = null)
    {
        var previousMetadata = _cursorMetadata;
        if (_hostPointer == value && (ReferenceEquals(previousMetadata, pointer) ||
            (previousMetadata is not null && pointer is not null && previousMetadata.PointerType == pointer.PointerType &&
             previousMetadata.PointerVisible == pointer.PointerVisible && previousMetadata.PointerWidth == pointer.PointerWidth &&
             previousMetadata.PointerHeight == pointer.PointerHeight && previousMetadata.PointerPitch == pointer.PointerPitch &&
             previousMetadata.HotspotX == pointer.HotspotX && previousMetadata.HotspotY == pointer.HotspotY &&
             previousMetadata.PointerShape.AsSpan().SequenceEqual(pointer.PointerShape)))) return;
        _hostPointer = value;
        _cursorMetadata = pointer;
        long generation = Volatile.Read(ref _generation);
        post(() =>
        {
            nint child = Handle;
            if (child == 0 || generation != Volatile.Read(ref _generation)) return;
            if (pointer is { PointerShape.Length: > 0 })
            {
                if (_systemCursorShape is null || _systemCursorShape.PointerType != pointer.PointerType || _systemCursorShape.PointerWidth != pointer.PointerWidth || _systemCursorShape.PointerHeight != pointer.PointerHeight ||
                    _systemCursorShape.PointerPitch != pointer.PointerPitch || _systemCursorShape.HotspotX != pointer.HotspotX || _systemCursorShape.HotspotY != pointer.HotspotY ||
                    !_systemCursorShape.PointerShape.AsSpan().SequenceEqual(pointer.PointerShape))
                {
                    NativeSystemCursor next;
                    try { next = new NativeSystemCursor(pointer); }
                    catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or ArgumentException)
                    {
                        cursorError(error);
                        ClearSystemCursor(); _systemCursorShape = null;
                        _systemCursorVisible = false; _hostPointer = false;
                        if (GetCursorPos(out var failedPoint) && WindowFromPoint(failedPoint) == child) UpdateCursor(child, failedPoint);
                        return;
                    }
                    var previous = _systemCursor;
                    _systemCursor = next; _systemCursorShape = pointer;
                    if (previous is not null && GetCursor() == previous.Handle) SetCursor(next.Handle);
                    previous?.Dispose();
                }
                _systemCursorVisible = pointer.PointerVisible;
            }
            else
            {
                ClearSystemCursor(); _systemCursorShape = null; _systemCursorVisible = false;
            }
            if (child != 0 && GetCursorPos(out var point) && WindowFromPoint(point) == child)
                UpdateCursor(child, point);
        });
    }

    internal void SetSyncedCursor(bool active, RemoteCursorMode mode = RemoteCursorMode.Default, nint cursorHandle = 0)
    {
        nint previousHandle = _syncedCursorHandle;
        _usingSyncedCursor = active;
        _syncedCursorMode = active ? mode : RemoteCursorMode.Default;
        _syncedCursorHandle = active && mode == RemoteCursorMode.Shape ? cursorHandle : 0;
        if (active)
        {
            ClearSystemCursor();
            _systemCursorShape = null;
            _cursorMetadata = null;
            _systemCursorVisible = false;
            _hostPointer = false;
        }
        nint child = Handle;
        if (child != 0 && GetCursorPos(out var point) && (WindowFromPoint(point) == child || GetCapture() == child))
            UpdateCursor(child, point);
        else if (previousHandle != 0 && previousHandle != _syncedCursorHandle && GetCursor() == previousHandle)
            SetCursor(ArrowCursor);
    }

    internal nint ActiveCursorHandleForTest => _usingSyncedCursor ? _syncedCursorHandle : (_systemCursor?.Handle ?? 0);
    internal RemoteCursorMode ActiveCursorModeForTest => _usingSyncedCursor ? _syncedCursorMode :
        (_hostPointer ? (_systemCursorVisible ? RemoteCursorMode.Shape : RemoteCursorMode.HostManaged) : RemoteCursorMode.Default);

    private void ClearSystemCursor()
    {
        if (_systemCursor is null) return;
        if (GetCursor() == _systemCursor.Handle) SetCursor(ArrowCursor);
        _systemCursor.Dispose(); _systemCursor = null;
    }

    private void UpdateCursor(nint hwnd, Point point)
    {
        bool overRemote = GetForegroundWindow() == GetAncestor(hwnd, 2) &&
            LocalPointerOverlay?.Invoke(point.X, point.Y) != true &&
            ScreenToClient(hwnd, ref point) && GetClientRect(hwnd, out var bounds) &&
            TryPosition(point.X, point.Y, bounds.Right, bounds.Bottom, false, out _, out _);
        nint desired;
        if (_usingSyncedCursor)
        {
            desired = !overRemote ? ArrowCursor : _syncedCursorMode switch
            {
                RemoteCursorMode.Shape => _syncedCursorHandle != 0 ? _syncedCursorHandle : ArrowCursor,
                RemoteCursorMode.Hidden or RemoteCursorMode.HostManaged => 0,
                _ => ArrowCursor
            };
        }
        else
        {
            desired = _hostPointer && overRemote ? (_systemCursorVisible ? _systemCursor?.Handle ?? 0 : 0) : ArrowCursor;
        }
        if (GetCursor() != desired) SetCursor(desired);
    }

    private bool SendRichPosition(nint hwnd,nint packed,bool dragging,bool screen=false,bool standaloneMove=false)
    {
        var point=new Point{X=(short)((long)packed&65535),Y=(short)((long)packed>>16)};
        if(screen&&!ScreenToClient(hwnd,ref point))return false;
        if(!GetClientRect(hwnd,out var rect)||!TryPosition(point.X,point.Y,rect.Right,rect.Bottom,dragging,out int x,out int y))return false;
        if (standaloneMove && PointerMove is { } move) move(x, y);
        else RichInput?.Invoke(new("move",X:x,Y:y));
        return true;
    }
    internal bool TryPosition(double x,double y,int width,int height,bool dragging,out int nx,out int ny)
    {
        nx=ny=0;var size=Volatile.Read(ref _videoSize);int vw=size?.Width??0,vh=size?.Height??0;
        if(width<=0||height<=0||width>8192||height>8192||vw<=0||vh<=0)return false;
        return VideoViewport.Calculate(width,height,vw,vh,Volatile.Read(ref _viewport)).TryNormalize(x,y,dragging,out nx,out ny);
    }

    private bool SendLegacyPosition(nint hwnd,nint packed,bool dragging,bool screen=false,bool standaloneMove=false)
    {
        var point=new Point{X=(short)((long)packed&65535),Y=(short)((long)packed>>16)};
        if(screen&&!ScreenToClient(hwnd,ref point))return false;
        if(!GetClientRect(hwnd,out var client)||!TryPosition(point.X,point.Y,client.Right,client.Bottom,dragging,out int nx,out int ny))return false;
        if (standaloneMove && PointerMove is { } move) move(nx, ny);
        else Input?.Invoke(0,false,nx,ny);
        return true;
    }

    private bool RouteRichPointer(nint hwnd,int message,nint wParam,nint lParam)
    {
        if(message is <0x200 or >0x20E)return false;
        if(GetForegroundWindow()!=GetAncestor(hwnd,2))return true;
        bool dragging = GetCapture()==hwnd&&_pointerButtons.Count>0;
        switch (message)
        {
            case 0x200:
                SendRichPosition(hwnd,lParam,dragging,standaloneMove:true);return true;
            case 0x20A or 0x20E:
            {
                int delta=(short)((long)wParam>>16);
                if(delta==0||!SendRichPosition(hwnd,lParam,dragging,true))return true;
                FocusRemoteKeyboard();
                var cleanup = PreparePointerAction?.Invoke(OwnsKeyboard);
                try { RichInput?.Invoke(message==0x20A?new("wheel",WheelY:delta):new("wheel",WheelX:delta)); }
                finally { cleanup?.Invoke(); }
                return true;
            }
        }

        int button=message switch{0x201 or 0x202 or 0x203=>1,0x204 or 0x205 or 0x206=>2,0x207 or 0x208 or 0x209=>3,0x20B or 0x20C or 0x20D=>3+(int)(((long)wParam>>16)&65535),_=>0};
        if(button is <1 or >5)return true;
        bool up=message is 0x202 or 0x205 or 0x208 or 0x20C;
        if(up)
        {
            if(!_pointerButtons.Remove(button))return true;
            SendRichPosition(hwnd,lParam,true);RichInput?.Invoke(new("button",Button:button,Up:true));
            if(_pointerButtons.Count==0&&GetCapture()==hwnd)ReleaseCapture();
        }
        else
        {
            if(!SendRichPosition(hwnd,lParam,dragging))return true;
            FocusRemoteKeyboard();
            var cleanup = PreparePointerAction?.Invoke(OwnsKeyboard);
            try { if (GetCapture() != hwnd) SetCapture(hwnd);_pointerButtons.Add(button);RichInput?.Invoke(new("button",Button:button)); }
            finally { cleanup?.Invoke(); }
        }
        return true;
    }
    internal bool TabInto()
    {
        SetFocus(Handle);
        return _keyboardOwned = GetFocus() == Handle;
    }

    internal bool RouteKeyboard(nint hwnd, int message, nint wParam, nint lParam)
    {
        nint root = Handle == 0 ? 0 : GetAncestor(Handle, 2);
        if (Input is null && RichInput is null || !_keyboardOwned || Handle == 0 || GetFocus() != Handle || GetForegroundWindow() != root || (hwnd != Handle && hwnd != root)) return false;
        if (message is 0x100 or 0x101 or 0x104 or 0x105)
        {
            int key = (int)wParam;
            if (LetWindowsHandleKey?.Invoke(key, lParam, message is 0x101 or 0x105) == true) return false;
            if (key == 0xE5) key = (int)ImmGetVirtualKey(Handle);
            if(RichInput is not null)
            {
                try{foreach(var input in InputProtocol.KeyMessage(key,(long)lParam,message is 0x101 or 0x105))RichInput(input);}
                catch(System.IO.InvalidDataException){InputBacklogExceeded?.Invoke();}
            }
            else{key=RemoteKeyboardKeys.Resolve(key,lParam);if(key is >0 and <255&&key!=0xE5)Input?.Invoke(key,message is 0x101 or 0x105,0,0);}
            return true; // Never also translate this into local text/accelerators.
        }
        return message is 0x102 or 0x103 or 0x106 or 0x107 or 0x286;
    }
    internal nint ProcessMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x200:
            {
                bool startedTracking = false;
                if (!_mouseTracking)
                {
                    var tracking = new MouseTracking { Size = (uint)Marshal.SizeOf<MouseTracking>(), Flags = 2, Window = hwnd };
                    _mouseTracking = TrackMouseEvent(ref tracking);
                    startedTracking = true;
                }
                int clientX = (short)((long)lParam & 65535), clientY = (short)((long)lParam >> 16);
                bool inClient = GetClientRect(hwnd, out var clientBounds) &&
                    clientX >= 0 && clientY >= 0 && clientX < clientBounds.Right && clientY < clientBounds.Bottom;
                bool hasPosition = GetCursorPos(out var position);
                bool overOverlay = hasPosition && LocalPointerOverlay?.Invoke(position.X, position.Y) == true;
                if (startedTracking || inClient != _lastPointerInClient || overOverlay != _lastPointerOverOverlay)
                {
                    _lastPointerInClient = inClient;
                    _lastPointerOverOverlay = overOverlay;
                    PointerRegionChanged?.Invoke();
                }
                if (hasPosition) UpdateCursor(hwnd, position);
                break;
            }
            case 0x2A3:
                _mouseTracking = false;
                _lastPointerInClient = false;
                _lastPointerOverOverlay = false;
                PointerRegionChanged?.Invoke(); // WM_MOUSELEAVE, including toolbar entry.
                break;
            case 0x233:
                try
                {
                    if(_filesDropped is not null)
                    {
                        uint count=DragQueryFile(wParam,uint.MaxValue,null,0);
                        if(count is >0 and <=128)
                        {
                            var paths=new List<string>();
                            for(uint i=0;i<count;i++){uint length=DragQueryFile(wParam,i,null,0);if(length is 0 or >32767){paths.Clear();break;}var path=new System.Text.StringBuilder((int)length+1);DragQueryFile(wParam,i,path,(uint)path.Capacity);paths.Add(path.ToString());}
                            _filesDropped(paths.ToArray());
                        }
                    }
                }
                finally{DragFinish(wParam);}handled=true;return 0;
            case 0x20 when wParam == hwnd && (ushort)(long)lParam == 1 && GetCursorPos(out var cursor):
                UpdateCursor(hwnd, cursor);
                handled = true;
                return 1;
        }

        const int mouseMove = 0x200, leftDown = 0x201, leftUp = 0x202, leftDouble = 0x203, rightDown = 0x204, rightUp = 0x205, rightDouble = 0x206, wheel = 0x20A;
        switch (message)
        {
            case 0x8:
            {
                _keyboardOwned = false; if (!_focusingKeyboard) InputFocusLost?.Invoke();
                break;
            }
            case 0x7:
                _keyboardOwned = true;
                break;
            case 0x215:
                _pointerButtons.Clear();InputCaptureLost?.Invoke();
                break;
            case 0x5 or 0xF or 0x18 or 0x2E0:
                RenderInvalidated?.Invoke();
                break;
        }

        var pointer = new Point { X = (short)((long)lParam & 65535),Y = (short)((long)lParam >> 16) };
        if (message is >= 0x200 and <= 0x20E && LocalPointerOverlay is not null &&
            (message is 0x20A or 0x20E || ClientToScreen(hwnd, ref pointer)) &&
            LocalPointerOverlay(pointer.X, pointer.Y))
        {
            _pointerButtons.Clear();
            InputCaptureLost?.Invoke();
            ReleaseInputCapture();
            handled = true;
            // Native child HWND clicks bypass the owner's popup light-dismiss handling.
            const int middleDown = 0x207, middleDouble = 0x209, xDown = 0x20B, xDouble = 0x20D;
            if (message is leftDown or leftDouble or rightDown or rightDouble or middleDown or middleDouble or xDown or xDouble)
                OverlayPointerPressed?.Invoke();
            return message is 0x20B or 0x20C or 0x20D ? 1 : 0;
        }
        if(RichInput is not null&&RouteRichPointer(hwnd,message,wParam,lParam)){handled=true;return message is 0x20B or 0x20C or 0x20D?1:0;}
        if (message is >= mouseMove and <= 0x20E && GetForegroundWindow() != GetAncestor(hwnd, 2))
        {
            handled = true;
            return 0;
        }
        bool legacyDragging = GetCapture() == hwnd && _pointerButtons.Count > 0;
        switch (message)
        {
            case mouseMove:
                SendLegacyPosition(hwnd,lParam,legacyDragging,standaloneMove:true);
                handled = true;
                break;
            case leftDown or leftDouble or rightDown or rightDouble:
            {
                if (SendLegacyPosition(hwnd, lParam, legacyDragging))
                {
                    bool left = message is leftDown or leftDouble;
                    FocusRemoteKeyboard();
                    var cleanup = PreparePointerAction?.Invoke(OwnsKeyboard);
                    try { if (GetCapture() != hwnd) SetCapture(hwnd); _pointerButtons.Add(left ? 1 : 2); Input?.Invoke(left ? 256 : 257, false, 0, 0); }
                    finally { cleanup?.Invoke(); }
                }
                handled = true;
                break;
            }
            case leftUp or rightUp:
            {
                if(_pointerButtons.Remove(message==leftUp?1:2)){SendLegacyPosition(hwnd,lParam,true);Input?.Invoke(message == leftUp ? 256 : 257, true, 0, 0);}if(_pointerButtons.Count==0&&GetCapture()==hwnd)ReleaseCapture();handled = true;
                break;
            }
            case wheel:
            {
                int delta = (short)(((long)wParam >> 16) & 0xffff);
                if (delta != 0 && SendLegacyPosition(hwnd, lParam, legacyDragging, true))
                {
                    FocusRemoteKeyboard();
                    var cleanup = PreparePointerAction?.Invoke(OwnsKeyboard);
                    try { Input?.Invoke(delta > 0 ? 258 : 259, false, 0, 0); }
                    finally { cleanup?.Invoke(); }
                }
                handled = true;
                break;
            }
            case 0x100 or 0x101 or 0x104 or 0x105 or 0x102 or 0x103 or 0x106 or 0x107 or 0x286:
                handled = RouteKeyboard(hwnd, message, wParam, lParam);
                break;
        }
        // The framework adapter must forward unhandled layout and teardown messages.
        return 0;
    }
}
