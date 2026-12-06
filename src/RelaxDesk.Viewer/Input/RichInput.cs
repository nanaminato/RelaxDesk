using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using RelaxDesk.Core;

namespace RelaxDesk.Viewer;

public sealed partial class ViewerWindow
{
    int inputVersion;
    bool inputAuthorized;
    long droppedPointerMoves;
    readonly PressedRemoteInputs richHeld=new();
    internal Func<int, bool>? LocalKeyDownOverride;
    static readonly (int VirtualKey, int ScanCode, bool Extended)[] PointerModifiers =
    [
        (0xA0, 0x2A, false), // Left Shift
        (0xA1, 0x36, false), // Right Shift
        (0xA2, 0x1D, false), // Left Ctrl
        (0xA3, 0x1D, true),  // Right Ctrl
        (0xA4, 0x38, false), // Left Alt
        (0xA5, 0x38, true),  // Right Alt
    ];
    bool IsLocalKeyDown(int virtualKey) =>
        LocalKeyDownOverride is { } probe ? probe(virtualKey) : (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    Action? PreparePointerModifiers(bool keepHeld) =>
        IsActive ? SynchronizePointerModifiers(keepHeld) : null;

    Action? SynchronizePointerModifiers(bool keepHeld)
    {
        if (smoke is not null || !inputAuthorized || !viewportInputReady || session is null || session.IsCancellationRequested)
            return null;
        if (displaySession is not null && !displaySession.Ready)
            return null;
        List<RemoteInput>? temporaryRich = null;
        List<int>? temporaryLegacy = null;
        foreach (var (vk, scan, extended) in PointerModifiers)
        {
            if (!IsLocalKeyDown(vk)) continue;
            if (inputVersion == InputProtocol.Version)
            {
                if (richHeld.IsKeyHeld(vk)) continue;
                var down = new RemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: extended, Up: false);
                SendRich(down);
                if (!keepHeld && richHeld.IsKeyHeld(vk))
                {
                    temporaryRich ??= [];
                    temporaryRich.Add(down with { Up = true });
                }
            }
            else
            {
                if (heldInputs.Contains(vk)) continue;
                Send(vk, false);
                if (!keepHeld && heldInputs.Contains(vk))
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
    void FocusRemoteSurface()
    {
        if (!desktopView || previewing || smoke is not null || !IsActive || WindowState == WindowState.Minimized) return;
        if (session is null || session.IsCancellationRequested || sessionToolbar?.ShortcutMenu.IsOpen == true) return;
        if (nativeView is { Visibility: Visibility.Visible }) nativeView.FocusInput();
        else if (image.IsVisible) image.Focus();
    }
    void SendRich(RemoteInput input) => SendRich(input, discardOnBacklog: false);
    bool lockedConsoleInput;
    void SendSecureAttention()
    {
        if (lockedConsoleInput) SendRich(new("sas"));
    }
    void SendPointerMove(int x, int y) => Send(0, false, x, y, discardOnBacklog: true);

    void SendRich(RemoteInput input, bool discardOnBacklog, bool heldRelease = false)
    {
        if(smoke is not null||!inputAuthorized||inputVersion!=InputProtocol.Version||session is null||session.IsCancellationRequested)return;
        if(displaySession is not null&&!displaySession.Ready)return;
        if(!viewportInputReady)return;
        if(!InputProtocol.Valid(input)){session.Cancel();return;}
        string? displayId = null;
        if (input.Kind is not ("release" or "sas") && displayWindows.FirstOrDefault(view =>
            view.IndependentOnly && view.Window.IsActive) is { } independent)
        {
            // Key/button releases from our held state still apply to the Host
            // desktop after an independent stream retires its display binding.
            if (DisplayWindowInputReady(independent)) displayId = independent.Region.DisplayId;
            else if (!heldRelease) return;
        }
        if(!outgoing.TryWrite(InputProtocol.Encode(input,++sequence,displaySession?.Generation??0,displayId)))
        {
            if (discardOnBacklog) Interlocked.Increment(ref droppedPointerMoves);
            else session.Cancel();
            return;
        }
        richHeld.Update(input);
    }
    void SendRawKey(int key,nint flags,bool up)
    {
        if(inputVersion!=InputProtocol.Version){Send(RemoteKeyboardKeys.Resolve(key,flags),up);return;}
        try{foreach(var input in InputProtocol.KeyMessage(key,(long)flags,up))SendRich(input);}
        catch(System.IO.InvalidDataException){session?.Cancel();}
    }
    bool BitmapPosition(Point point,bool dragging,bool standaloneMove=false)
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
    void ConfigurePointerInput()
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
    bool SendBitmapWheel(Point point, int delta, int horizontalDelta = 0)
    {
        if ((delta == 0 && horizontalDelta == 0) || !BitmapPosition(point, dragging: Mouse.Captured == image)) return false;
        if (IsActive && !image.IsKeyboardFocusWithin) image.Focus();
        var cleanup = PreparePointerModifiers(IsActive && image.IsKeyboardFocusWithin);
        try
        {
            if (inputVersion == InputProtocol.Version) SendRich(new("wheel", WheelX: horizontalDelta, WheelY: delta));
            else if (delta != 0) Send(delta > 0 ? 258 : 259, false);
        }
        finally { cleanup?.Invoke(); }
        return true;
    }
    void SendPointerButton(MouseButton button,bool up)
    {
        int number=button switch{MouseButton.Left=>1,MouseButton.Right=>2,MouseButton.Middle=>3,MouseButton.XButton1=>4,MouseButton.XButton2=>5,_=>0};
        if(number==0)return;if(inputVersion==2)SendRich(new("button",Button:number,Up:up));else if(number<=2)Send(number==1?256:257,up);
    }
    void ResetInputState()
    {inputAuthorized=false;inputVersion=0;lockedConsoleInput=false;sessionToolbar?.SetSecureAttention(null);richHeld.ReleaseAll();heldInputs.ReleaseAll();CloseTextInput();}
}
