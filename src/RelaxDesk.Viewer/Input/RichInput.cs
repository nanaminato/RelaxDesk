using RelaxDesk.Windows.Viewer;
using System.Windows;
using System.Windows.Input;
using RelaxDesk.Core.Input;
using RelaxDesk.Viewer.Input;

namespace RelaxDesk.Viewer.Connection;

public sealed partial class ViewerWindow
{
    private int _inputVersion;
    private bool _inputAuthorized;
    private long _droppedPointerMoves;
    private readonly PressedRemoteInputs _richHeld=new();
    internal Func<int, bool>? LocalKeyDownOverride;

    private static readonly (int VirtualKey, int ScanCode, bool Extended)[] PointerModifiers =
    [
        (0xA0, 0x2A, false), // Left Shift
        (0xA1, 0x36, false), // Right Shift
        (0xA2, 0x1D, false), // Left Ctrl
        (0xA3, 0x1D, true),  // Right Ctrl
        (0xA4, 0x38, false), // Left Alt
        (0xA5, 0x38, true),  // Right Alt
    ];

    private bool IsLocalKeyDown(int virtualKey) =>
        LocalKeyDownOverride is { } probe ? probe(virtualKey) : (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private Action? PreparePointerModifiers(bool keepHeld) =>
        IsActive ? SynchronizePointerModifiers(keepHeld) : null;

    private Action? SynchronizePointerModifiers(bool keepHeld)
    {
        if (_smoke is not null || !_inputAuthorized || !_viewportInputReady || _session is null || _session.IsCancellationRequested)
            return null;
        if (_displaySession is not null && !_displaySession.Ready)
            return null;
        List<RemoteInput>? temporaryRich = null;
        List<int>? temporaryLegacy = null;
        foreach (var (vk, scan, extended) in PointerModifiers)
        {
            if (!IsLocalKeyDown(vk)) continue;
            if (_inputVersion == InputProtocol.Version)
            {
                if (_richHeld.IsKeyHeld(vk)) continue;
                var down = new RemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: extended, Up: false);
                SendRich(down);
                if (!keepHeld && _richHeld.IsKeyHeld(vk))
                {
                    temporaryRich ??= [];
                    temporaryRich.Add(down with { Up = true });
                }
            }
            else
            {
                if (_heldInputs.Contains(vk)) continue;
                Send(vk, false);
                if (!keepHeld && _heldInputs.Contains(vk))
                {
                    temporaryLegacy ??= [];
                    temporaryLegacy.Add(vk);
                }
            }
        }
        if (temporaryRich is not null)
            return () =>
            {
                for (int i = temporaryRich.Count - 1; i >= 0; i--)
                    SendRich(temporaryRich[i]);
            };
        if (temporaryLegacy is not null)
            return () =>
            {
                for (int i = temporaryLegacy.Count - 1; i >= 0; i--)
                    Send(temporaryLegacy[i], true);
            };
        return null;
    }

    private void FocusRemoteSurface()
    {
        if (!_desktopView || _previewing || _smoke is not null || !IsActive || WindowState == WindowState.Minimized) return;
        if (_session is null || _session.IsCancellationRequested || _sessionToolbar?.ShortcutMenu.IsOpen == true) return;
        if (_nativeView is { Visibility: Visibility.Visible }) _nativeView.FocusInput();
        else if (image.IsVisible) image.Focus();
    }

    private void SendRich(RemoteInput input) => SendRich(input, discardOnBacklog: false);
    private bool _lockedConsoleInput;

    private void SendSecureAttention()
    {
        if (_lockedConsoleInput) SendRich(new("sas"));
    }

    private void SendPointerMove(int x, int y) => Send(0, false, x, y, discardOnBacklog: true);

    private long SendRich(RemoteInput input, bool discardOnBacklog, bool heldRelease = false)
    {
        if(_smoke is not null||!_inputAuthorized||_inputVersion!=InputProtocol.Version||_session is null||_session.IsCancellationRequested)return 0;
        if(_displaySession is not null&&!_displaySession.Ready)return 0;
        if(!_viewportInputReady)return 0;
        if(!InputProtocol.Valid(input)){_session.Cancel();return 0;}
        string? displayId = null;
        if (input.Kind is not ("release" or "sas") && Enumerable.FirstOrDefault<DisplayWindow>(_displayWindows, view =>
            view.IndependentOnly && view.Window.IsActive) is { } independent)
        {
            // Key/button releases from our held state still apply to the Host
            // desktop after an independent stream retires its display binding.
            if (DisplayWindowInputReady(independent)) displayId = independent.Region.DisplayId;
            else if (!heldRelease) return 0;
        }
        long sequence = Interlocked.Increment(ref _sequence);
        if(!_outgoing.TryWrite(InputProtocol.Encode(input,sequence,_displaySession?.Generation??0,displayId)))
        {
            if (discardOnBacklog) Interlocked.Increment(ref _droppedPointerMoves);
            else _session.Cancel();
            return 0;
        }
        _richHeld.Update(input);
        return sequence;
    }

    private void SendRawKey(int key,nint flags,bool up)
    {
        if(_inputVersion!=InputProtocol.Version){Send(RemoteKeyboardKeys.Resolve(key,flags),up);return;}
        try{foreach(var input in InputProtocol.KeyMessage(key,(long)flags,up))SendRich(input);}
        catch(System.IO.InvalidDataException){_session?.Cancel();}
    }

    private bool BitmapPosition(Point point,bool dragging,bool standaloneMove=false)
    {
        var screen = videoPanel.PointToScreen(point);
        if (IsLocalPointer(screen.X, screen.Y))
        {
            ReleaseHeldInputs();
            return false;
        }
        var dpi=System.Windows.Media.VisualTreeHelper.GetDpi(videoPanel);
        if(!TryViewportLayout(out var layout)||!layout.TryNormalize(point.X*dpi.DpiScaleX,point.Y*dpi.DpiScaleY,dragging,out int x,out int y))return false;
        if (standaloneMove)
            SendPointerMove(x, y);
        else
            Send(0,false,x,y);
        return true;
    }

    private void ConfigurePointerInput()
    {
        image.MouseMove+=(_,e)=>{if(IsActive)BitmapPosition(e.GetPosition(videoPanel),Mouse.Captured==image,standaloneMove:true);};
        image.MouseDown+=(_,e)=>
        {
            bool dragging = Mouse.Captured == image;
            if(!IsActive||!BitmapPosition(e.GetPosition(videoPanel),dragging))return;
            if(!image.IsKeyboardFocusWithin)image.Focus();
            var cleanup = PreparePointerModifiers(image.IsKeyboardFocusWithin);
            try { Mouse.Capture(image);SendPointerButton(e.ChangedButton,false); }
            finally { cleanup?.Invoke(); }
            e.Handled=true;
        };
        image.MouseUp+=(_,e)=>
        {
            if((Mouse.Captured==image||image.IsMouseOver) && BitmapPosition(e.GetPosition(videoPanel),Mouse.Captured==image))SendPointerButton(e.ChangedButton,true);
            if(e.LeftButton==MouseButtonState.Released&&e.RightButton==MouseButtonState.Released&&e.MiddleButton==MouseButtonState.Released&&e.XButton1==MouseButtonState.Released&&e.XButton2==MouseButtonState.Released && Mouse.Captured == image)Mouse.Capture(null);
            e.Handled=true;
        };
        image.LostMouseCapture+=(_,_)=>ReleaseMouseButtons();
        image.MouseWheel+=(_,e)=>
        {
            if (IsActive) SendBitmapWheel(e.GetPosition(videoPanel), e.Delta);
            e.Handled = true;
        };
    }

    private bool SendBitmapWheel(Point point, int delta, int horizontalDelta = 0)
    {
        if ((delta == 0 && horizontalDelta == 0) || !BitmapPosition(point, dragging: Mouse.Captured == image)) return false;
        if (IsActive && !image.IsKeyboardFocusWithin) image.Focus();
        var cleanup = PreparePointerModifiers(IsActive && image.IsKeyboardFocusWithin);
        try
        {
            if (_inputVersion == InputProtocol.Version) SendRich(new("wheel", WheelX: horizontalDelta, WheelY: delta));
            else if (delta != 0) Send(delta > 0 ? 258 : 259, false);
        }
        finally { cleanup?.Invoke(); }
        return true;
    }

    private void SendPointerButton(MouseButton button,bool up)
    {
        int number=button switch{MouseButton.Left=>1,MouseButton.Right=>2,MouseButton.Middle=>3,MouseButton.XButton1=>4,MouseButton.XButton2=>5,_=>0};
        if(number==0)return;if(_inputVersion==2)SendRich(new("button",Button:number,Up:up));else if(number<=2)Send(number==1?256:257,up);
    }

    private void ResetInputState()
    {_supportsTextInjectionPolicy=false;_inputAuthorized=false;_inputVersion=0;_lockedConsoleInput=false;_sessionToolbar?.SetSecureAttention(null);_richHeld.ReleaseAll();_heldInputs.ReleaseAll();CloseTextInput();}
}
