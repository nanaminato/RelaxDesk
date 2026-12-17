using Android.Graphics;
using Android.Views;
using Android.Widget;
using RelaxDesk.Mobile.Media;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;

namespace RelaxDesk.Mobile;

public sealed partial class RemoteSessionActivity
{
    const int TouchpadDoubleTapMilliseconds = 300;
    readonly TouchpadScrollState touchpadScroll = new();
    bool touchpadDragCandidate, touchpadDragging, touchpadPinchMode;
    long lastTouchpadTapUpMs = -1;
    float lastTouchpadTapX, lastTouchpadTapY;
    float pairStartDist;
    (float X, float Y) pairStartFirst, pairStartSecond;

    void ToggleModifier(ref bool state, Button btn, int vk, int scan, bool ext)
    {
        if (session is null) return;
        state = !state;
        var p = AndroidTheme.GetPalette(this);
        btn.SetTextColor(state ? p.AccentText : p.KeyText);
        btn.Background = AndroidTheme.MakeInteractive(state ? p.AccentBg : p.KeyBg, Dp(6), Color.ParseColor("#2EFFFFFF"));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: !state));
    }

    void SendTapKey(int vk, int scan, bool ext)
    {
        if (session is null) return;
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: false));
        session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: true));
        ReleaseStickyModifiers();
    }

    void ReleaseStickyModifiers()
    {
        if (stickyCtrl) ToggleModifier(ref stickyCtrl, ctrlBtn, 0xA2, 0x1D, false);
        if (stickyAlt) ToggleModifier(ref stickyAlt, altBtn, 0xA4, 0x38, false);
        if (stickyShift) ToggleModifier(ref stickyShift, shiftBtn, 0xA0, 0x2A, false);
        if (stickyWin) ToggleModifier(ref stickyWin, winBtn, 0x5B, 0x5B, true);
    }

    void ResetTouchInput()
    {
        ReleaseStickyModifiers();
        session?.ReleaseAllInputs();
        gesture.Reset();
        touchpadDragCandidate = touchpadDragging = touchpadPinchMode = false;
        lastTouchpadTapUpMs = -1;
        touchpadScroll.Reset();
        touchDownTimeMs = null;
        movedSinceDown = false;
    }

    void OnStageTouch(object? sender, View.TouchEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || session is null) return;
        e.Handled = true;
        if (!session.CanSendInput || session.InputSuspended) return;

        if (ev.ActionMasked == MotionEventActions.Cancel)
        {
            ResetTouchInput();
            return;
        }
        int pointers = ev.PointerCount;
        var action = ev.ActionMasked;

        if (pointers >= 2)
        {
            if (touchpadDragging)
            {
                session.SendInput(new CoreRemoteInput("button", Button: 1, Up: true));
                touchpadDragging = false;
            }
            touchpadDragCandidate = false;
            lastTouchpadTapUpMs = -1;
            touchpadPinchMode = false;
            touchpadScroll.Reset();
            HandleMultiTouch(ev, action, pointers);
            return;
        }

        if (gesture.MultiplePointers)
        {
            if (action == MotionEventActions.Up)
            {
                gesture.Reset();
                touchDownTimeMs = null;
            }
            return;
        }

        float x = ev.GetX();
        float y = ev.GetY();

        switch (action)
        {
            case MotionEventActions.Down:
                touchDownTimeMs = ev.EventTime;
                touchDownX = lastTouchX = x;
                touchDownY = lastTouchY = y;
                movedSinceDown = false;
                if (touchpadMode)
                {
                    touchpadDragCandidate = lastTouchpadTapUpMs >= 0 &&
                        ev.EventTime - lastTouchpadTapUpMs <= TouchpadDoubleTapMilliseconds &&
                        Math.Abs(x - lastTouchpadTapX) <= touchSlop * 2 &&
                        Math.Abs(y - lastTouchpadTapY) <= touchSlop * 2;
                    lastTouchpadTapUpMs = -1;
                    touchpadDragging = false;
                }
                else if (viewport.TryViewToNormalized(x, y, true, out int nx, out int ny))
                {
                    cursorView.UpdateLocalPosition(x, y);
                    session.SendInput(new CoreRemoteInput("move", X: nx, Y: ny));
                    gesture.BeginDirect();
                    session.SendInput(new CoreRemoteInput("button", Button: 1, Up: false));
                }
                break;

            case MotionEventActions.Move:
                float mdx = x - lastTouchX;
                float mdy = y - lastTouchY;
                if (!movedSinceDown && TouchGestureState.Moved((touchDownX, touchDownY), (x, y), touchSlop))
                    movedSinceDown = true;
                lastTouchX = x;
                lastTouchY = y;

                if (touchpadMode)
                {
                    if (touchpadDragCandidate && !touchpadDragging && movedSinceDown)
                    {
                        touchpadDragging = true;
                        touchpadDragCandidate = false;
                        session.SendInput(new CoreRemoteInput("button", Button: 1, Up: false));
                    }
                    if (viewport.TryApplyRelativeDelta(mdx, mdy, touchpadSensitivity, out int rx, out int ry))
                    {
                        if (viewport.TryNormalizedToView(rx, ry, out float vx, out float vy))
                            cursorView.UpdateLocalPosition(vx, vy);
                        session.SendInput(new CoreRemoteInput("move", X: rx, Y: ry));
                    }
                }
                else if (viewport.TryViewToNormalized(x, y, true, out int tx, out int ty))
                {
                    cursorView.UpdateLocalPosition(x, y);
                    session.SendInput(new CoreRemoteInput("move", X: tx, Y: ty));
                }
                break;

            case MotionEventActions.Up:
                if (touchpadMode)
                {
                    if (touchpadDragging)
                    {
                        session.SendInput(new CoreRemoteInput("button", Button: 1, Up: true));
                        touchpadDragging = false;
                        touchpadDragCandidate = false;
                        lastTouchpadTapUpMs = -1;
                    }
                    else if (touchDownTimeMs is long downTime && !movedSinceDown)
                    {
                        int button = ev.EventTime - downTime >= TouchGestureState.LongPressMilliseconds ? 2 : 1;
                        SendTouchClick(button);
                        touchpadDragCandidate = false;
                        if (button == 1)
                        {
                            lastTouchpadTapUpMs = ev.EventTime;
                            lastTouchpadTapX = x;
                            lastTouchpadTapY = y;
                        }
                        else lastTouchpadTapUpMs = -1;
                    }
                    else
                    {
                        touchpadDragCandidate = false;
                        lastTouchpadTapUpMs = -1;
                    }
                }
                else if (gesture.ReleaseDirect())
                {
                    session.SendInput(new CoreRemoteInput("button", Button: 1, Up: true));
                }
                movedSinceDown = false;
                touchDownTimeMs = null;
                break;
        }
    }

    void HandleMultiTouch(MotionEvent ev, MotionEventActions action, int pointers)
    {
        bool firstPair = !gesture.MultiplePointers && action == MotionEventActions.PointerDown;
        if (gesture.EnterMultiplePointers())
            session!.SendInput(new CoreRemoteInput("button", Button: 1, Up: true));
        if (pointers > 2)
        {
            gesture.CancelPair();
            return;
        }

        var first = (X: ev.GetX(0), Y: ev.GetY(0));
        var second = (X: ev.GetX(1), Y: ev.GetY(1));
        if (action == MotionEventActions.PointerUp)
        {
            if (gesture.EndPair(ev.GetPointerId(ev.ActionIndex) == secondPointerId,
                ev.EventTime, first, second, touchSlop))
                SendTouchClick(2);
            return;
        }

        float dx = first.X - second.X;
        float dy = first.Y - second.Y;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        float midX = (first.X + second.X) * 0.5f;
        float midY = (first.Y + second.Y) * 0.5f;

        if (firstPair)
        {
            secondPointerId = ev.GetPointerId(ev.ActionIndex);
            var anchor = ev.ActionIndex == 0 ? second : first;
            bool eligible = !movedSinceDown && touchDownTimeMs is not null &&
                !TouchGestureState.Moved((touchDownX, touchDownY), anchor, touchSlop);
            gesture.BeginPair(eligible, ev.EventTime, first, second);
            prevPinchDist = Math.Max(1f, dist);
            pairStartDist = prevPinchDist;
            pairStartFirst = first;
            pairStartSecond = second;
            touchpadPinchMode = false;
            touchpadScroll.Reset();
            lastTouchX = midX;
            lastTouchY = midY;
        }
        else if (action == MotionEventActions.Move && touchpadMode)
        {
            MoveTouchpadPair(first, second, midX, midY, dist);
        }
        else if (action == MotionEventActions.Move && gesture.MovePair(first, second, touchSlop))
        {
            float scale = dist / Math.Max(1f, prevPinchDist);
            viewport.ApplyScaleAndPan(scale, midX, midY, midX - lastTouchX, midY - lastTouchY);
            prevPinchDist = Math.Max(1f, dist);
            lastTouchX = midX;
            lastTouchY = midY;
            UpdateVideoSurfaceLayout();
            ShowZoomHint();
        }
    }

    void MoveTouchpadPair((float X, float Y) first, (float X, float Y) second, float midX, float midY, float dist)
    {
        if (!touchpadPinchMode)
        {
            bool moved = TouchGestureState.Moved(pairStartFirst, first, touchSlop) ||
                         TouchGestureState.Moved(pairStartSecond, second, touchSlop);
            float ratio = dist / Math.Max(1f, pairStartDist);
            if (MathF.Abs(ratio - 1f) > 0.15f)
            {
                touchpadPinchMode = true;
                viewport.ApplyScaleAndPan(dist / Math.Max(1f, pairStartDist), midX, midY, 0, 0);
                UpdateVideoSurfaceLayout();
                ShowZoomHint();
            }
            else if (moved)
            {
                var wheel = touchpadScroll.Accumulate(midX - lastTouchX, midY - lastTouchY, Dp(28));
                if (wheel.WheelX != 0 || wheel.WheelY != 0)
                    session?.SendInput(new CoreRemoteInput("wheel", WheelX: wheel.WheelX, WheelY: wheel.WheelY));
            }
        }
        else
        {
            float scale = dist / Math.Max(1f, prevPinchDist);
            viewport.ApplyScaleAndPan(scale, midX, midY, midX - lastTouchX, midY - lastTouchY);
            UpdateVideoSurfaceLayout();
            ShowZoomHint();
        }
        prevPinchDist = Math.Max(1f, dist);
        lastTouchX = midX;
        lastTouchY = midY;
    }

    void SendTouchClick(int button)
    {
        session?.SendInput(new CoreRemoteInput("button", Button: button, Up: false));
        session?.SendInput(new CoreRemoteInput("button", Button: button, Up: true));
    }

    void OnStageGenericMotion(object? sender, View.GenericMotionEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || session is null) return;

        if (!session.CanSendInput || session.InputSuspended) return;
        if (ev.Action == MotionEventActions.HoverMove)
        {
            if (viewport.TryViewToNormalized(ev.GetX(), ev.GetY(), false, out int nx, out int ny))
            {
                cursorView.UpdateLocalPosition(ev.GetX(), ev.GetY());
                session.SendInput(new CoreRemoteInput("move", X: nx, Y: ny));
                e.Handled = true;
            }
        }
        else if (ev.Action == MotionEventActions.Scroll)
        {
            int wheelY = (int)Math.Round(ev.GetAxisValue(Axis.Vscroll) * 120f);
            int wheelX = (int)Math.Round(ev.GetAxisValue(Axis.Hscroll) * 120f);
            if (wheelX != 0 || wheelY != 0)
            {
                session.SendInput(new CoreRemoteInput("wheel", WheelX: wheelX, WheelY: wheelY));
                e.Handled = true;
            }
        }
        else if (ev.ActionMasked is MotionEventActions.ButtonPress or MotionEventActions.ButtonRelease)
        {
            // Primary mouse clicks arrive through the touch stream. Secondary,
            // middle and navigation buttons only arrive as button events.
            int mapped = ((int)ev.ActionButton) switch
            {
                2 => 2,
                4 => 3,
                8 => 4,
                16 => 5,
                _ => 0
            };
            if (mapped != 0)
            {
                if (viewport.TryViewToNormalized(ev.GetX(), ev.GetY(), true, out int nx, out int ny))
                {
                    cursorView.UpdateLocalPosition(ev.GetX(), ev.GetY());
                    session.SendInput(new CoreRemoteInput("move", X: nx, Y: ny));
                }
                session.SendInput(new CoreRemoteInput("button", Button: mapped,
                    Up: ev.ActionMasked == MotionEventActions.ButtonRelease));
                e.Handled = true;
            }
        }
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (session is not null && AndroidKeyMapper.TryMap(keyCode, out int vk, out int scan, out bool ext))
        {
            session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: false, Repeat: (e?.RepeatCount ?? 0) > 0));
            return true;
        }
        return base.OnKeyDown(keyCode, e);
    }

    public override bool OnKeyUp(Keycode keyCode, KeyEvent? e)
    {
        if (session is not null && AndroidKeyMapper.TryMap(keyCode, out int vk, out int scan, out bool ext))
        {
            session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: true));
            return true;
        }
        return base.OnKeyUp(keyCode, e);
    }
}
