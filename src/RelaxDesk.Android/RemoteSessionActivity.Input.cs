using Android.Graphics;
using Android.Views;
using Android.Widget;
using RelaxDesk.Mobile.Media;
using RelaxDesk.Mobile.Media.Input;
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
    Java.Lang.Runnable? longPressRunnable;
    long scheduledLongPressToken;
    long touchGestureToken;

    void InitializeExternalInput()
    {
        inputRouter = new AndroidInputRouter(
            this,
            viewport,
            cursorView,
            stage,
            () => session,
            () => touchpadSensitivity,
            () => Dp(28),
            () => Dp(24),
            (scale, fx, fy, panX, panY) =>
            {
                viewport.ApplyScaleAndPan(scale, fx, fy, panX, panY);
                UpdateVideoSurfaceLayout();
                if (MathF.Abs(scale - 1f) > 0.001f) ShowZoomHint();
            },
            onReleaseCaptureAndShowToolbar: () =>
            {
                if (sessionPill.Visibility != ViewStates.Visible)
                    sessionPill.Visibility = ViewStates.Visible;
                if (!pillExpanded)
                    collapseBtn.PerformClick();
            },
            onSendSecureAttention: () =>
            {
                if (session is { SupportsSecureAttention: true } active)
                    active.SendInput(new CoreRemoteInput("sas"));
                else
                    Toast.MakeText(this, AndroidStrings.Get("sas_unsupported"), ToastLength.Short)?.Show();
            },
            onModifiersChanged: RefreshModifierKeyVisuals,
            onClearImeComposing: () => keyboardIme?.ClearComposingBuffer(),
            onUnmappableShortcut: ShowUnmappableShortcutFeedback,
            onPointerCaptureStateChanged: UpdatePointerCaptureUi,
            onExternalHint: isMouse =>
            {
                if (ExternalInputPreferences.TryConsumeOneTimeHint(this, isMouse))
                {
                    string key = isMouse ? "hint_external_mouse" : "hint_external_keyboard";
                    Toast.MakeText(this, AndroidStrings.Get(key), ToastLength.Long)?.Show();
                }
            });

        deviceMonitor = new InputDeviceMonitor(
            this,
            inputRouter.Trace,
            onDeviceRemoved: id => inputRouter.OnDeviceRemoved(id),
            onExternalDeviceDetected: info =>
            {
                if (info.IsKeyboard && keyboardOpen && ExternalInputPreferences.TryConsumeOneTimeHint(this, isMouse: false))
                    Toast.MakeText(this, AndroidStrings.Get("hint_external_keyboard"), ToastLength.Long)?.Show();
            });

        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            stage.CapturedPointer += (_, e) =>
            {
                if (e.Event is not null)
                    e.Handled = inputRouter.HandleCapturedPointer(e.Event);
            };
        }

        // Touch-accessible exit button shown while pointer capture is active
        var palette = AndroidTheme.GetPalette(this);
        exitCaptureBtn = new Button(this)
        {
            Text = AndroidStrings.Get("pointer_capture_exit"),
            TextSize = 12f,
            Visibility = ViewStates.Gone
        };
        exitCaptureBtn.SetAllCaps(false);
        exitCaptureBtn.SetPadding(Dp(12), 0, Dp(12), 0);
        exitCaptureBtn.Background = AndroidTheme.MakeRounded(palette.AccentBg, Dp(16));
        exitCaptureBtn.SetTextColor(palette.AccentText);
        exitCaptureBtn.Click += (_, _) => inputRouter.ExitPointerCapture();
        ((FrameLayout)sessionRoot).AddView(exitCaptureBtn, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, Dp(36), GravityFlags.Top | GravityFlags.End)
        {
            TopMargin = Dp(12),
            RightMargin = Dp(12)
        });

        ApplyExternalInputPreferences();
    }

    void ApplyExternalInputPreferences()
    {
        if (inputRouter is null) return;
        inputRouter.SupportsHostTextInjectionPolicy = session?.SupportsTextInjectionPolicy == true;
        inputRouter.KeyboardMode = ExternalInputPreferences.ReadKeyboardInputMode(this, deviceId);
        inputRouter.ScrollMode = ExternalInputPreferences.ReadScrollMode(this);
        inputRouter.EdgeAutoPanEnabled = ExternalInputPreferences.ReadEdgeAutoPan(this);
        UpdateImeInputType();
    }

    void TogglePointerCapture()
    {
        if (inputRouter is null) return;
        if (inputRouter.IsPointerCaptured)
        {
            inputRouter.ExitPointerCapture();
            return;
        }
        if (!inputRouter.RequestPointerCapture(HasWindowFocus))
        {
            Toast.MakeText(this, AndroidStrings.Get("pointer_capture_unavailable"), ToastLength.Short)?.Show();
            return;
        }
        uiHandler?.PostDelayed(() => inputRouter.CheckPointerCaptureTimeout(), PointerCaptureStateMachine.RequestTimeoutMilliseconds + 50);
    }

    void UpdatePointerCaptureUi(bool captured)
    {
        if (exitCaptureBtn is not null)
            exitCaptureBtn.Visibility = captured ? ViewStates.Visible : ViewStates.Gone;
        if (captured)
            Toast.MakeText(this, AndroidStrings.Get("pointer_capture_active_hint"), ToastLength.Long)?.Show();
    }

    void ScheduleLongPressTimer()
    {
        CancelLongPressTimer();
        scheduledLongPressToken = ++touchGestureToken;
        longPressRunnable ??= new Java.Lang.Runnable(OnLongPressTimeout);
        uiHandler?.PostDelayed(longPressRunnable, TouchGestureState.LongPressMilliseconds);
    }

    void OnLongPressTimeout()
    {
        if (scheduledLongPressToken != touchGestureToken || session is null || !session.CanSendInput || session.InputSuspended)
            return;
        if (movedSinceDown || touchpadDragging || touchpadDragCandidate || gesture.MultiplePointers)
            return;
        if (!gesture.TryFireLongPress())
            return;
        stage?.PerformHapticFeedback(FeedbackConstants.LongPress);
        SendTouchClick(2);
    }

    void CancelLongPressTimer()
    {
        touchGestureToken++;
        if (longPressRunnable is not null)
            uiHandler?.RemoveCallbacks(longPressRunnable);
    }

    void ResetTouchInput()
    {
        CancelLongPressTimer();
        inputRouter?.ReleaseAll("reset_touch_input");
        ReleaseStickyModifiers();
        session?.ReleaseAllInputs();
        gesture.Reset();
        touchpadDragCandidate = touchpadDragging = touchpadPinchMode = false;
        lastTouchpadTapUpMs = -1;
        touchpadScroll.Reset();
        touchDownTimeMs = null;
        movedSinceDown = false;
    }

    void SendTouchButton(int button, bool up)
    {
        var input = new CoreRemoteInput("button", Button: button, Up: up);
        if (touchpadMode && !up)
        {
            if (inputRouter != null) inputRouter.TrySendTouchpadPress(input);
            else if (session != null) TouchpadInput.TryPress(viewport, null, input, session.SendInput);
            return;
        }
        if (inputRouter is not null)
        {
            if (up) inputRouter.TrySendOwnedRelease(InputOwner.Touch, input);
            else inputRouter.TrySendOwnedPress(InputOwner.Touch, input);
        }
        else
        {
            session?.SendInput(input);
        }
    }

    void OnStageTouch(object? sender, View.TouchEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || session is null) return;

        // Route physical mouse, stylus and Android 14+ touchpad gestures before touch handling
        if (inputRouter is not null && inputRouter.TryHandleStageTouch(ev, out bool consumed))
        {
            e.Handled = consumed;
            return;
        }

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
            CancelLongPressTimer();
            bool wasTouchpadDragging = touchpadDragging;
            if (touchpadDragging)
            {
                SendTouchButton(1, up: true);
                touchpadDragging = false;
            }
            touchpadDragCandidate = false;
            lastTouchpadTapUpMs = -1;
            HandleMultiTouch(ev, action, pointers, wasTouchpadDragging);
            return;
        }

        if (gesture.MultiplePointers)
        {
            if (action == MotionEventActions.Up)
            {
                CancelLongPressTimer();
                gesture.Reset();
                touchDownTimeMs = null;
                movedSinceDown = false;
            }
            return;
        }

        float x = ev.GetX();
        float y = ev.GetY();

        switch (action)
        {
            case MotionEventActions.Down:
                CancelLongPressTimer();
                gesture.Reset();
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
                    if (!touchpadDragCandidate)
                        ScheduleLongPressTimer();
                }
                else if (inputRouter?.HasAnyMouseButtonHeldByDevice() != true &&
                         viewport.TryViewToNormalized(x, y, true, out int nx, out int ny))
                {
                    cursorView.UpdateLocalPosition(x, y);
                    session.SendInput(new CoreRemoteInput("move", X: nx, Y: ny));
                    gesture.BeginDirectPending();
                    ScheduleLongPressTimer();
                }
                break;

            case MotionEventActions.Move:
                if (gesture.LongPressFired)
                    break;

                if (!movedSinceDown)
                {
                    float deadzone = touchSlop * TouchGestureState.LongPressSlopMultiplier;
                    if (!TouchGestureState.Moved((touchDownX, touchDownY), (x, y), deadzone))
                        break;

                    movedSinceDown = true;
                    CancelLongPressTimer();
                    lastTouchX = x;
                    lastTouchY = y;

                    if (touchpadMode)
                    {
                        if (touchpadDragCandidate && !touchpadDragging)
                        {
                            touchpadDragging = true;
                            touchpadDragCandidate = false;
                            SendTouchButton(1, up: false);
                        }
                        break;
                    }

                    if (gesture.CommitDirectDrag())
                        SendTouchButton(1, up: false);
                }

                float mdx = x - lastTouchX;
                float mdy = y - lastTouchY;
                lastTouchX = x;
                lastTouchY = y;

                if (touchpadMode)
                {
                    if (viewport.TryApplyRelativeDelta(mdx, mdy, touchpadSensitivity, out int rx, out int ry))
                    {
                        if (viewport.TryNormalizedToView(rx, ry, out float vx, out float vy))
                            cursorView.UpdateLocalPosition(vx, vy);
                        session.SendInput(new CoreRemoteInput("move", X: rx, Y: ry));
                    }
                }
                else if (gesture.DirectButtonDown && viewport.TryViewToNormalized(x, y, true, out int tx, out int ty))
                {
                    cursorView.UpdateLocalPosition(x, y);
                    session.SendInput(new CoreRemoteInput("move", X: tx, Y: ty));
                }
                break;

            case MotionEventActions.Up:
                CancelLongPressTimer();
                if (touchpadMode)
                {
                    if (touchpadDragging)
                    {
                        SendTouchButton(1, up: true);
                        touchpadDragging = false;
                        touchpadDragCandidate = false;
                        lastTouchpadTapUpMs = -1;
                    }
                    else if (gesture.LongPressFired)
                    {
                        touchpadDragCandidate = false;
                        lastTouchpadTapUpMs = -1;
                    }
                    else if (touchDownTimeMs is long downTime && !movedSinceDown)
                    {
                        int button = ev.EventTime - downTime >= TouchGestureState.LongPressMilliseconds ? 2 : 1;
                        if (button == 2)
                            stage?.PerformHapticFeedback(FeedbackConstants.LongPress);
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
                    SendTouchButton(1, up: true);
                }
                else if (gesture.ConsumeDirectTap())
                {
                    bool isLongPress = touchDownTimeMs is long downTime &&
                        ev.EventTime - downTime >= TouchGestureState.LongPressMilliseconds;
                    if (isLongPress)
                        stage?.PerformHapticFeedback(FeedbackConstants.LongPress);
                    SendTouchClick(isLongPress ? 2 : 1);
                }
                gesture.Reset();
                movedSinceDown = false;
                touchDownTimeMs = null;
                break;
        }
    }

    void HandleMultiTouch(MotionEvent ev, MotionEventActions action, int pointers, bool wasTouchpadDragging)
    {
        bool firstPair = !gesture.MultiplePointers && action == MotionEventActions.PointerDown;
        bool wasDirectDragging = gesture.EnterMultiplePointers();
        if (wasDirectDragging)
            SendTouchButton(1, up: true);
        if (pointers > 2)
        {
            gesture.CancelPair();
            return;
        }

        var first = (X: ev.GetX(0), Y: ev.GetY(0));
        var second = (X: ev.GetX(1), Y: ev.GetY(1));
        if (action == MotionEventActions.PointerUp)
        {
            if (gesture.EndPair(ev.EventTime, first, second, touchSlop))
            {
                stage?.PerformHapticFeedback(FeedbackConstants.LongPress);
                SendTouchClick(2);
            }
            return;
        }

        float dx = first.X - second.X;
        float dy = first.Y - second.Y;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        float midX = (first.X + second.X) * 0.5f;
        float midY = (first.Y + second.Y) * 0.5f;

        if (action == MotionEventActions.PointerDown)
        {
            if (firstPair)
            {
                bool eligible = !wasDirectDragging && !wasTouchpadDragging && !gesture.LongPressFired;
                gesture.BeginPair(eligible, ev.EventTime, first, second);
                pairStartDist = Math.Max(1f, dist);
                pairStartFirst = first;
                pairStartSecond = second;
                touchpadPinchMode = false;
                touchpadScroll.Reset();
            }
            // Always re-anchor distance and midpoint on any 2-finger PointerDown
            // so lifting and re-placing one finger never causes a sudden zoom jump.
            prevPinchDist = Math.Max(1f, dist);
            lastTouchX = midX;
            lastTouchY = midY;
        }
        else if (action == MotionEventActions.Move && touchpadMode)
        {
            MoveTouchpadPair(first, second, midX, midY, dist);
        }
        else if (action == MotionEventActions.Move && gesture.MovePair(first, second, touchSlop))
        {
            float scale = ViewportMapper.ComputePinchScale(prevPinchDist, dist, Dp(96));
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
            float pairSlop = touchSlop * TouchGestureState.PairTapSlopMultiplier;
            bool moved = TouchGestureState.Moved(pairStartFirst, first, pairSlop) ||
                         TouchGestureState.Moved(pairStartSecond, second, pairSlop);
            float ratio = dist / Math.Max(1f, pairStartDist);
            if (MathF.Abs(ratio - 1f) > 0.15f)
            {
                gesture.CancelPair();
                touchpadPinchMode = true;
                ShowZoomHint();
            }
            else if (moved)
            {
                gesture.CancelPair();
                var wheel = touchpadScroll.Accumulate(midX - lastTouchX, midY - lastTouchY, Dp(28));
                if (wheel.WheelX != 0 || wheel.WheelY != 0)
                    session?.SendInput(new CoreRemoteInput("wheel", WheelX: wheel.WheelX, WheelY: wheel.WheelY));
            }
        }
        else
        {
            float scale = ViewportMapper.ComputePinchScale(prevPinchDist, dist, Dp(96));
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
        SendTouchButton(button, up: false);
        SendTouchButton(button, up: true);
    }

    void OnStageGenericMotion(object? sender, View.GenericMotionEventArgs e)
    {
        var ev = e.Event;
        if (ev is null || session is null || inputRouter is null) return;
        e.Handled = inputRouter.HandleStageGenericMotion(ev);
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        // Primary physical keyboard routing happens in DispatchKeyEvent / DispatchKeyEventPreIme.
        // Keep this fallback only when inputRouter is not yet initialized.
        if (inputRouter is null && session is { CanSendInput: true, InputSuspended: false } &&
            AndroidKeyMapper.TryMap(keyCode, out int vk, out int scan, out bool ext))
        {
            session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: false, Repeat: (e?.RepeatCount ?? 0) > 0));
            return true;
        }
        return base.OnKeyDown(keyCode, e);
    }

    public override bool OnKeyUp(Keycode keyCode, KeyEvent? e)
    {
        if (inputRouter is null && session is not null &&
            AndroidKeyMapper.TryMap(keyCode, out int vk, out int scan, out bool ext))
        {
            session.SendInput(new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: true));
            return true;
        }
        return base.OnKeyUp(keyCode, e);
    }
}
