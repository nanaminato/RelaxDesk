using Android.Content;
using Android.OS;
using Android.Views;
using RelaxDesk.Core.Input;
using RelaxDesk.Mobile.Media;
using RelaxDesk.Mobile.Media.Input;
using CoreRemoteInput = RelaxDesk.Core.Input.RemoteInput;

namespace RelaxDesk.Mobile;

/// <summary>
/// Central Android input router separating physical mouse, external touchpad gestures,
/// physical keyboard, stylus, and touchscreen finger events.
/// All calls run on the Android UI thread.
/// </summary>
internal sealed class AndroidInputRouter
{
    readonly Context context;
    readonly ViewportMapper viewport;
    readonly RemoteCursorView cursorView;
    readonly View stageView;
    readonly Func<RemoteDesktopSession?> getSession;
    readonly Func<float> getSensitivity;
    readonly Func<float> getPixelsPerNotch;
    readonly Func<float> getEdgeMarginPx;
    readonly Action<float, float, float, float, float> applyLocalScaleAndPan;
    readonly Action onReleaseCaptureAndShowToolbar;
    readonly Action onSendSecureAttention;
    readonly Action onModifiersChanged;
    readonly Action onClearImeComposing;
    readonly Action onUnmappableShortcut;
    readonly Action<bool> onPointerCaptureStateChanged;
    readonly Action<bool> onExternalHint;

    readonly MouseButtonReconciler buttonReconciler = new();
    readonly InputOwnershipTracker ownership = new();
    readonly KeyboardInputEngine keyboardEngine;
    readonly ScrollAccumulator scrollAccumulator = new();
    readonly PointerCaptureStateMachine pointerCapture = new();
    readonly InputTrace trace = new();

    bool systemPointerHidden;
    int lastCapturedMouseDeviceId = -1;

    public KeyboardInputMode KeyboardMode
    {
        get => keyboardEngine.Mode;
        set
        {
            if (keyboardEngine.Mode == value) return;
            ReleaseAll("input_mode_changed");
            onClearImeComposing();
            keyboardEngine.Mode = value;
        }
    }
    public bool SupportsHostTextInjectionPolicy
    {
        get => keyboardEngine.SupportsHostTextInjectionPolicy;
        set => keyboardEngine.SupportsHostTextInjectionPolicy = value;
    }
    public bool EdgeAutoPanEnabled { get; set; } = true;
    public ScrollEmissionMode ScrollMode
    {
        get => scrollAccumulator.Mode;
        set => scrollAccumulator.Mode = value;
    }

    public InputTrace Trace => trace;
    public InputOwnershipTracker Ownership => ownership;
    public KeyboardInputEngine Keyboard => keyboardEngine;
    public ModifierStateManager Modifiers => keyboardEngine.Modifiers;
    public bool IsPointerCaptured => pointerCapture.IsCaptured;
    public PointerCaptureState CaptureState => pointerCapture.State;

    public AndroidInputRouter(
        Context context,
        ViewportMapper viewport,
        RemoteCursorView cursorView,
        View stageView,
        Func<RemoteDesktopSession?> getSession,
        Func<float> getSensitivity,
        Func<float> getPixelsPerNotch,
        Func<float> getEdgeMarginPx,
        Action<float, float, float, float, float> applyLocalScaleAndPan,
        Action onReleaseCaptureAndShowToolbar,
        Action onSendSecureAttention,
        Action onModifiersChanged,
        Action onClearImeComposing,
        Action onUnmappableShortcut,
        Action<bool> onPointerCaptureStateChanged,
        Action<bool> onExternalHint)
    {
        this.context = context;
        this.viewport = viewport;
        this.cursorView = cursorView;
        this.stageView = stageView;
        this.getSession = getSession;
        this.getSensitivity = getSensitivity;
        this.getPixelsPerNotch = getPixelsPerNotch;
        this.getEdgeMarginPx = getEdgeMarginPx;
        this.applyLocalScaleAndPan = applyLocalScaleAndPan;
        this.onReleaseCaptureAndShowToolbar = onReleaseCaptureAndShowToolbar;
        this.onSendSecureAttention = onSendSecureAttention;
        this.onModifiersChanged = onModifiersChanged;
        this.onClearImeComposing = onClearImeComposing;
        this.onUnmappableShortcut = onUnmappableShortcut;
        this.onPointerCaptureStateChanged = onPointerCaptureStateChanged;
        this.onExternalHint = onExternalHint;
        this.keyboardEngine = new KeyboardInputEngine(ownership);
    }

    bool CanSend => getSession() is { CanSendInput: true, InputSuspended: false };

    public bool TrySendTouchpadPress(CoreRemoteInput button) =>
        getSession() is { CanSendInput: true, InputSuspended: false } active &&
        TouchpadInput.TryPress(viewport, ownership, button, active.SendInput);

    public bool TrySendOwnedPress(InputOwner owner, CoreRemoteInput input)
    {
        if (!CanSend) return false;
        var toSend = ownership.Press(owner, input);
        if (toSend is null) return false;
        return getSession()?.SendInput(toSend) == true;
    }

    public bool TrySendOwnedRelease(InputOwner owner, CoreRemoteInput input)
    {
        var toSend = ownership.Release(owner, input);
        if (toSend is null) return false;
        return getSession()?.SendInput(toSend) == true;
    }

    public bool HasAnyMouseButtonHeldByDevice() => ownership.HasAnyMouseButtonHeldByDevice();

    /// <summary>
    /// Routes MotionEvents arriving at stage.Touch. Returns true if handled as Mouse/Stylus/TouchpadGesture
    /// (caller should skip TouchInputHandler), or false if the event is Finger and should be handled by TouchInputHandler.
    /// </summary>
    public bool TryHandleStageTouch(MotionEvent ev, out bool consumed)
    {
        int toolType = ev.PointerCount > 0 ? (int)ev.GetToolType(ev.ActionIndex) : 0;
        int classification = OperatingSystem.IsAndroidVersionAtLeast(34) ? (int)ev.Classification : 0;
        var route = InputSourceClassifier.ClassifyMotion((int)ev.Source, toolType, classification);

        if (route == InputRoute.Finger)
        {
            consumed = false;
            return false;
        }

        if (route == InputRoute.TouchpadGesture)
        {
            consumed = HandleTouchpadGesture(ev, classification);
            trace.LogMotion(ev, route, insideVideo: true, consumed);
            return true;
        }

        if (route is InputRoute.Mouse or InputRoute.Stylus)
        {
            consumed = HandleAbsolutePointerMotion(ev, route);
            return true;
        }

        if (route == InputRoute.SystemNavigation)
        {
            consumed = false;
            return true;
        }

        // TouchpadRaw or Ignore
        trace.LogMotion(ev, route, insideVideo: false, consumed: false);
        consumed = false;
        return true;
    }

    public bool HandleStageGenericMotion(MotionEvent ev)
    {
        int toolType = ev.PointerCount > 0 ? (int)ev.GetToolType(ev.ActionIndex) : 0;
        int classification = OperatingSystem.IsAndroidVersionAtLeast(34) ? (int)ev.Classification : 0;
        var route = InputSourceClassifier.ClassifyMotion((int)ev.Source, toolType, classification);

        if (route == InputRoute.TouchpadGesture)
        {
            bool handled = HandleTouchpadGesture(ev, classification);
            trace.LogMotion(ev, route, insideVideo: true, handled);
            return handled;
        }

        if (route is not (InputRoute.Mouse or InputRoute.Stylus))
        {
            trace.LogMotion(ev, route, insideVideo: false, consumed: false);
            return false;
        }

        var action = ev.ActionMasked;
        if (action == MotionEventActions.HoverExit)
        {
            RestoreSystemPointer();
            trace.LogMotion(ev, route, insideVideo: false, consumed: false);
            return false;
        }

        if (action == MotionEventActions.Scroll)
        {
            if (!CanSend) return false;
            float v = ev.GetAxisValue(Axis.Vscroll);
            float h = ev.GetAxisValue(Axis.Hscroll);
            var (wx, wy) = scrollAccumulator.AccumulateAxis(ev.DeviceId, h, v);
            if (wx != 0 || wy != 0)
                getSession()?.SendInput(new CoreRemoteInput("wheel", WheelX: wx, WheelY: wy));
            trace.LogMotion(ev, route, insideVideo: true, consumed: true);
            return true;
        }

        return HandleAbsolutePointerMotion(ev, route);
    }

    bool HandleAbsolutePointerMotion(MotionEvent ev, InputRoute route)
    {
        var session = getSession();
        if (session is null) return false;

        if (route == InputRoute.Mouse)
            onExternalHint(true);

        var action = ev.ActionMasked;
        var owner = InputOwner.FromDevice(ev.DeviceId);

        if (action == MotionEventActions.Cancel)
        {
            var cancelButtons = buttonReconciler.CancelDevice(ev.DeviceId);
            foreach (var btn in cancelButtons)
                TrySendOwnedRelease(owner, btn);
            trace.LogMotion(ev, route, insideVideo: false, consumed: true);
            return true;
        }

        float x = ev.GetX();
        float y = ev.GetY();
        bool inside = viewport.TryViewToNormalized(x, y, clampOutside: false, out int nx, out int ny);
        bool hasHeld = buttonReconciler.GetHeldMask(ev.DeviceId) != 0;

        if (inside)
        {
            HideSystemPointer();
        }
        else if (!hasHeld)
        {
            RestoreSystemPointer();
        }

        // HoverMove outside video bounds: do not forward move or consume
        if (action is MotionEventActions.HoverMove or MotionEventActions.HoverEnter)
        {
            if (!inside || !CanSend)
            {
                trace.LogMotion(ev, route, insideVideo: inside, consumed: false);
                return false;
            }
            MaybeEdgeAutoPan(x, y);
            cursorView.UpdateLocalPosition(x, y);
            session.SendInput(new CoreRemoteInput("move", X: nx, Y: ny));
            trace.LogMotion(ev, route, insideVideo: true, consumed: true);
            return true;
        }

        // For button/touch actions: allow dragging outside bounds by clamping if a button is already held,
        // and always allow releasing held buttons outside bounds.
        bool sendMove = inside || hasHeld;
        if (sendMove && CanSend && viewport.TryViewToNormalized(x, y, clampOutside: true, out int moveX, out int moveY))
        {
            if (inside || hasHeld)
                MaybeEdgeAutoPan(x, y);
            cursorView.UpdateLocalPosition(x, y);
            session.SendInput(new CoreRemoteInput("move", X: moveX, Y: moveY));
        }

        // Reconcile button state transitions (position always sent before button)
        int rawButtons = (int)ev.ButtonState;
        // For Stylus/Mouse ACTION_DOWN where ButtonState may be 0 on some OEMs, treat primary as pressed when inside
        if (route == InputRoute.Stylus && action is MotionEventActions.Down or MotionEventActions.Move && rawButtons == 0)
            rawButtons = AndroidInputConstants.ButtonPrimary;

        bool allowNewPresses = inside && CanSend;
        var transitions = buttonReconciler.Reconcile(ev.DeviceId, rawButtons, allowNewPresses);
        foreach (var transition in transitions)
        {
            if (transition.Up)
                TrySendOwnedRelease(owner, transition);
            else
                TrySendOwnedPress(owner, transition);
        }

        // If outside video bounds and no buttons were held or transitioned, let local views (e.g. toolbar) handle it
        bool consumed = inside || hasHeld || transitions.Length > 0;
        trace.LogMotion(ev, route, inside, consumed);
        return consumed;
    }

    bool HandleTouchpadGesture(MotionEvent ev, int classification)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(34)) return false;

        if (classification == AndroidInputConstants.ClassificationTwoFingerSwipe)
        {
            if (ev.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
            {
                scrollAccumulator.ResetDevice(ev.DeviceId);
                return true;
            }
            if (!CanSend) return false;
            // AXIS_GESTURE_SCROLL_X_DISTANCE = 50, AXIS_GESTURE_SCROLL_Y_DISTANCE = 51
            float dx = ev.GetAxisValue((Axis)50);
            float dy = ev.GetAxisValue((Axis)51);
            var (wx, wy) = scrollAccumulator.AccumulatePixels(ev.DeviceId, -dx, dy, getPixelsPerNotch());
            if (wx != 0 || wy != 0)
                getSession()?.SendInput(new CoreRemoteInput("wheel", WheelX: wx, WheelY: wy));
            return true;
        }

        if (classification == AndroidInputConstants.ClassificationPinch)
        {
            if (ev.ActionMasked == MotionEventActions.Move)
            {
                // AXIS_GESTURE_PINCH_SCALE_FACTOR = 52
                float scale = ev.GetAxisValue((Axis)52);
                if (float.IsFinite(scale) && scale > 0.1f && scale < 10f && MathF.Abs(scale - 1f) > 0.001f)
                    applyLocalScaleAndPan(scale, ev.GetX(), ev.GetY(), 0f, 0f);
            }
            return true;
        }

        return false;
    }

    public bool HandleCapturedPointer(MotionEvent ev)
    {
        if (!pointerCapture.IsCaptured) return false;
        var session = getSession();
        if (session is null) return false;

        lastCapturedMouseDeviceId = ev.DeviceId;
        var owner = InputOwner.FromDevice(ev.DeviceId);

        if (ev.ActionMasked == MotionEventActions.Scroll)
        {
            if (!CanSend) return true;
            var (wx, wy) = scrollAccumulator.AccumulateAxis(ev.DeviceId, ev.GetAxisValue(Axis.Hscroll), ev.GetAxisValue(Axis.Vscroll));
            if (wx != 0 || wy != 0)
                session.SendInput(new CoreRemoteInput("wheel", WheelX: wx, WheelY: wy));
            return true;
        }

        float dx = ev.GetX();
        float dy = ev.GetY();
        if (CanSend && (dx != 0f || dy != 0f) &&
            viewport.TryApplyRelativeDelta(dx, dy, getSensitivity(), out int rx, out int ry))
        {
            if (viewport.TryNormalizedToView(rx, ry, out float vx, out float vy))
                cursorView.UpdateLocalPosition(vx, vy);
            session.SendInput(new CoreRemoteInput("move", X: rx, Y: ry));
        }

        var transitions = buttonReconciler.Reconcile(ev.DeviceId, (int)ev.ButtonState, allowNewPresses: CanSend);
        foreach (var transition in transitions)
        {
            if (transition.Up) TrySendOwnedRelease(owner, transition);
            else TrySendOwnedPress(owner, transition);
        }
        return true;
    }

    public bool RequestPointerCapture(bool hasWindowFocus)
    {
        bool supported = OperatingSystem.IsAndroidVersionAtLeast(26);
        long now = SystemClock.UptimeMillis();
        if (!pointerCapture.Request(now, supported, hasWindowFocus, CanSend))
            return false;

        stageView.Focusable = true;
        stageView.FocusableInTouchMode = true;
        stageView.RequestFocus();
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            stageView.RequestPointerCapture();
        return true;
    }

    public void CheckPointerCaptureTimeout()
    {
        if (pointerCapture.CheckTimeout(SystemClock.UptimeMillis()))
            onPointerCaptureStateChanged(false);
    }

    public void OnPlatformPointerCaptureChanged(bool hasCapture)
    {
        bool wasCaptured = pointerCapture.IsCaptured;
        pointerCapture.OnPlatformCaptureChanged(hasCapture);
        if (wasCaptured && !hasCapture)
            ReleaseCapturedMouseButtons();
        onPointerCaptureStateChanged(pointerCapture.IsCaptured);
    }

    public void ExitPointerCapture()
    {
        ReleaseCapturedMouseButtons();
        if (pointerCapture.Release() && OperatingSystem.IsAndroidVersionAtLeast(26))
            stageView.ReleasePointerCapture();
        onPointerCaptureStateChanged(false);
    }

    void ReleaseCapturedMouseButtons()
    {
        if (lastCapturedMouseDeviceId < 0) return;
        var owner = InputOwner.FromDevice(lastCapturedMouseDeviceId);
        foreach (var btn in buttonReconciler.CancelDevice(lastCapturedMouseDeviceId))
            TrySendOwnedRelease(owner, btn);
    }

    /// <summary>
    /// Activity-level DispatchKeyEvent interception for Passthrough mode (and mouse Back/Forward suppression).
    /// Returns true if the event was consumed and should not be passed to base.DispatchKeyEvent.
    /// </summary>
    public bool TryDispatchKeyEvent(KeyEvent ev, bool editorHasFocus, bool localUiHasFocus)
    {
        if (localUiHasFocus) return false;

        var device = ev.Device;
        int keyboardType = device is not null ? (int)device.KeyboardType : 0;
        bool isVirtual = device?.IsVirtual ?? (ev.DeviceId == -1);
        var route = InputSourceClassifier.ClassifyKey((int)ev.KeyCode, (int)ev.Source, keyboardType, isVirtual);

        if (route == InputRoute.SystemNavigation)
        {
            trace.LogKey(ev, route, consumed: false, mode: "sys");
            return false;
        }

        // Mouse-synthesized Back/Forward must be consumed so they don't navigate away from session
        if (route == InputRoute.Ignore &&
            (int)ev.KeyCode is AndroidInputConstants.KeycodeBack or AndroidInputConstants.KeycodeForward &&
            ((int)ev.Source & AndroidInputConstants.SourceMouse) == AndroidInputConstants.SourceMouse)
        {
            trace.LogKey(ev, route, consumed: true, mode: "mouse_side_suppress");
            return true;
        }

        if (route != InputRoute.Keyboard)
            return false;

        if (device is not null && OperatingSystem.IsAndroidVersionAtLeast(29) && device.IsExternal)
            onExternalHint(false);

        if (keyboardEngine.ShouldPhysicalKeyRouteToLocalIme((int)ev.KeyCode, (int)ev.MetaState, editorHasFocus, keyboardEngine.IsImeComposing))
            return false;

        if (keyboardEngine.ShouldPhysicalKeyEmitDirectUnicode((int)ev.KeyCode, ev.UnicodeChar, (int)ev.MetaState))
        {
            if (ev.Action == KeyEventActions.Down && CanSend)
            {
                string ch = ((char)ev.UnicodeChar).ToString();
                var chunks = KeyboardInputEngine.BuildUnicodeChunks(ch, keyboardEngine.CurrentTextMode());
                var session = getSession();
                foreach (var item in chunks)
                    session?.SendInput(item);
                trace.LogKey(ev, InputRoute.Keyboard, consumed: true, mode: "text_unicode");
            }
            return ev.Action is KeyEventActions.Down or KeyEventActions.Up;
        }

        bool consumed = ForwardPhysicalKey(ev, modeLabel: KeyboardMode == KeyboardInputMode.ScancodePreferred ? "scancode" : "auto_physical");
        return consumed;
    }

    /// <summary>
    /// Pre-IME interception called from RemoteImeEditText.DispatchKeyEventPreIme
    /// when the on-screen IME editor has focus.
    /// </summary>
    public bool TryDispatchKeyEventPreIme(KeyEvent ev, bool imeComposing)
    {
        var device = ev.Device;
        int keyboardType = device is not null ? (int)device.KeyboardType : 0;
        bool isVirtual = device?.IsVirtual ?? (ev.DeviceId == -1);
        var route = InputSourceClassifier.ClassifyKey((int)ev.KeyCode, (int)ev.Source, keyboardType, isVirtual);
        if (route != InputRoute.Keyboard)
            return false;

        if (keyboardEngine.ShouldPhysicalKeyRouteToLocalIme((int)ev.KeyCode, (int)ev.MetaState, editorHasFocus: true, imeComposing))
            return false;

        return ForwardPhysicalKey(ev, modeLabel: "pre_ime_bypass");
    }

    public void HandleExtendedModifierTap(RemoteModifier modifier)
    {
        var result = keyboardEngine.HandleExtendedModifierTap(modifier, SystemClock.UptimeMillis(), CanSend);
        DispatchKeyboardResult(result);
        trace.LogModifier(modifier, keyboardEngine.Modifiers.GetUiState(modifier), keyboardEngine.Modifiers.ActiveModifierMask, result.Outputs.Length);
    }

    public void HandleExtendedModifierLongPress(RemoteModifier modifier)
    {
        var result = keyboardEngine.HandleExtendedModifierLongPress(modifier, CanSend);
        DispatchKeyboardResult(result);
        trace.LogModifier(modifier, keyboardEngine.Modifiers.GetUiState(modifier), keyboardEngine.Modifiers.ActiveModifierMask, result.Outputs.Length);
    }

    public void HandleExtendedKeyTap(int virtualKey, int scanCode, bool extended)
    {
        var result = keyboardEngine.HandleExtendedKeyTap(virtualKey, scanCode, extended, CanSend);
        DispatchKeyboardResult(result);
    }

    public void HandleExtendedShiftedKeyTap(int virtualKey, int scanCode)
    {
        var result = keyboardEngine.HandleExtendedShiftedKeyTap(virtualKey, scanCode, CanSend);
        DispatchKeyboardResult(result);
    }

    public bool HandleImeCommitText(string text, long timestampMs)
    {
        var result = keyboardEngine.HandleImeCommitText(text, timestampMs, CanSend);
        DispatchKeyboardResult(result);
        trace.LogIme("commit", KeyboardMode, text.Length, keyboardEngine.Modifiers.ActiveModifierMask, result.RouteKind, result.Outputs.Length);
        return result.Consumed;
    }

    public bool HandleImeSetComposingText(string text, long timestampMs)
    {
        var result = keyboardEngine.HandleImeSetComposingText(text, timestampMs, CanSend);
        DispatchKeyboardResult(result);
        if (result.Consumed || result.Outputs.Length > 0)
            trace.LogIme("composing", KeyboardMode, text.Length, keyboardEngine.Modifiers.ActiveModifierMask, result.RouteKind, result.Outputs.Length);
        return result.Consumed;
    }

    public bool HandleImeFinishComposingText(long timestampMs)
    {
        var result = keyboardEngine.HandleImeFinishComposingText(timestampMs, CanSend);
        DispatchKeyboardResult(result);
        if (result.Outputs.Length > 0 || result.UnmappableShortcutFeedback)
            trace.LogIme("finish", KeyboardMode, 0, keyboardEngine.Modifiers.ActiveModifierMask, result.RouteKind, result.Outputs.Length);
        return result.Consumed;
    }

    public void HandleImeDeleteSurroundingText(int beforeLength, int afterLength)
    {
        var result = keyboardEngine.HandleImeDeleteSurroundingText(beforeLength, afterLength, CanSend);
        DispatchKeyboardResult(result);
        trace.LogIme("delete", KeyboardMode, beforeLength + afterLength, keyboardEngine.Modifiers.ActiveModifierMask, result.RouteKind, result.Outputs.Length);
    }

    public bool HandleImeKeyEvent(KeyEvent ev, long timestampMs)
    {
        if (ev.Action is not (KeyEventActions.Down or KeyEventActions.Up))
            return false;
        bool isDown = ev.Action == KeyEventActions.Down;
        var result = keyboardEngine.HandleImeKeyEvent(
            (int)ev.KeyCode,
            ev.ScanCode,
            ev.UnicodeChar,
            (int)ev.MetaState,
            isDown,
            timestampMs,
            CanSend);
        DispatchKeyboardResult(result);
        if (isDown && result.Consumed)
            trace.LogIme("key", KeyboardMode, 0, keyboardEngine.Modifiers.ActiveModifierMask, result.RouteKind, result.Outputs.Length);
        return result.Consumed;
    }

    void DispatchKeyboardResult(KeyboardDispatchResult result)
    {
        var session = getSession();
        if (session is not null && result.Outputs.Length > 0)
        {
            foreach (var item in result.Outputs)
                session.SendInput(item);
        }
        if (result.ClearImeComposing)
            onClearImeComposing();
        if (result.ModifiersChanged)
            onModifiersChanged();
        if (result.UnmappableShortcutFeedback)
            onUnmappableShortcut();
    }

    bool ForwardPhysicalKey(KeyEvent ev, string modeLabel)
    {
        var session = getSession();
        if (session is null) return false;

        if (ev.Action is not (KeyEventActions.Down or KeyEventActions.Up))
            return false;

        bool isDown = ev.Action == KeyEventActions.Down;
        bool ctrlHeld = ((int)ev.MetaState & AndroidInputConstants.MetaCtrlOn) != 0 ||
                        ownership.IsKeyHeldByVirtualKey(0xA2) || ownership.IsKeyHeldByVirtualKey(0xA3);
        bool altHeld = ((int)ev.MetaState & AndroidInputConstants.MetaAltOn) != 0 ||
                       ownership.IsKeyHeldByVirtualKey(0xA4) || ownership.IsKeyHeldByVirtualKey(0xA5);

        if (isDown && ev.RepeatCount == 0)
        {
            var localAction = InputSourceClassifier.CheckLocalControlChord((int)ev.KeyCode, ctrlHeld, altHeld);
            if (localAction != LocalControlAction.None)
            {
                ReleaseAll("local_control_chord");
                if (localAction == LocalControlAction.ReleaseCaptureAndShowToolbar)
                {
                    ExitPointerCapture();
                    onReleaseCaptureAndShowToolbar();
                }
                else if (localAction == LocalControlAction.SendSecureAttention)
                {
                    onSendSecureAttention();
                }
                trace.LogKey(ev, InputRoute.Keyboard, consumed: true, mode: "local_chord");
                return true;
            }
        }

        if (!AndroidKeyMapper.TryMap(ev, out int vk, out int scan, out bool ext))
        {
            trace.LogKey(ev, InputRoute.Keyboard, consumed: false, mode: modeLabel);
            return false;
        }

        var owner = InputOwner.FromDevice(ev.DeviceId);
        var keyInput = new CoreRemoteInput("key", VirtualKey: vk, ScanCode: scan, Extended: ext, Up: !isDown, Repeat: isDown && ev.RepeatCount > 0);

        if (isDown)
        {
            if (!CanSend)
            {
                // Consume mapped key while gated so Android doesn't trigger fallback navigation (e.g. Esc -> Back)
                trace.LogKey(ev, InputRoute.Keyboard, consumed: true, mode: "gated");
                return true;
            }
            CoreRemoteInput? toSend = ev.RepeatCount > 0
                ? ownership.Repeat(owner, keyInput)
                : ownership.Press(owner, keyInput);
            if (toSend is not null)
                session.SendInput(toSend);
        }
        else
        {
            var toSend = ownership.Release(owner, keyInput);
            if (toSend is not null)
                session.SendInput(toSend);

            // Auto-release OneShot UI modifiers when a physical non-modifier key completes a tap;
            // Locked UI modifiers remain active until explicitly unlocked.
            if (!ModifierStateManager.IsModifierVirtualKey(vk))
                ReleaseOneShotUiModifiers();
        }

        trace.LogKey(ev, InputRoute.Keyboard, consumed: true, mode: modeLabel);
        return true;
    }

    public void ReleaseOneShotUiModifiers()
    {
        var released = keyboardEngine.Modifiers.ReleaseOneShotUiModifiers();
        if (released.Length == 0) return;
        var session = getSession();
        foreach (var item in released)
            session?.SendInput(item);
        onModifiersChanged();
    }

    public void ReleaseAllUiModifiers()
    {
        var released = keyboardEngine.Modifiers.ReleaseAllUiModifiers();
        if (released.Length > 0)
        {
            var session = getSession();
            foreach (var item in released)
                session?.SendInput(item);
        }
        onModifiersChanged();
    }

    public void OnDeviceRemoved(int deviceId)
    {
        var owner = InputOwner.FromDevice(deviceId);
        buttonReconciler.RemoveDevice(deviceId);
        scrollAccumulator.ResetDevice(deviceId);
        var released = ownership.ReleaseOwner(owner);
        var session = getSession();
        foreach (var item in released)
            session?.SendInput(item);
        if (deviceId == lastCapturedMouseDeviceId && pointerCapture.IsCaptured)
            ExitPointerCapture();
        trace.LogRelease("device_removed", released.Length, buttonReconciler.DuplicateSuppressedCount, ownership.OrphanReleaseCount);
    }

    public void ReleaseKeyboardDevices(string reason)
    {
        var released = keyboardEngine.ResetAll(includeProtocolRelease: true);
        var session = getSession();
        foreach (var item in released)
            session?.SendInput(item);
        buttonReconciler.Reset();
        scrollAccumulator.Reset();
        onModifiersChanged();
        trace.LogRelease(reason, released.Length, buttonReconciler.DuplicateSuppressedCount, ownership.OrphanReleaseCount);
    }

    public void ReleaseAll(string reason)
    {
        var released = keyboardEngine.ResetAll(includeProtocolRelease: true);
        var session = getSession();
        foreach (var item in released)
            session?.SendInput(item);
        buttonReconciler.Reset();
        scrollAccumulator.Reset();
        RestoreSystemPointer();
        onModifiersChanged();
        trace.LogRelease(reason, released.Length, buttonReconciler.DuplicateSuppressedCount, ownership.OrphanReleaseCount);
    }

    /// <summary>
    /// Called when RemoteDesktopSession already released remote inputs (e.g. network fallback or display change).
    /// Resets local ownership and UI state without re-emitting packets.
    /// </summary>
    public void OnSessionInputsReleased()
    {
        keyboardEngine.OnSessionInputsReleased();
        buttonReconciler.Reset();
        scrollAccumulator.Reset();
        onModifiersChanged();
        trace.LogRelease("session_reset", 0, buttonReconciler.DuplicateSuppressedCount, ownership.OrphanReleaseCount);
    }

    void MaybeEdgeAutoPan(float viewX, float viewY)
    {
        if (!EdgeAutoPanEnabled || viewport.Zoom <= 1.01f) return;
        float margin = getEdgeMarginPx();
        if (margin <= 0f) return;
        int vw = stageView.Width;
        int vh = stageView.Height;
        if (vw <= 0 || vh <= 0) return;

        float panX = 0f, panY = 0f;
        const float maxStep = 14f;
        if (viewX < margin) panX = (1f - viewX / margin) * maxStep;
        else if (viewX > vw - margin) panX = -((viewX - (vw - margin)) / margin) * maxStep;
        if (viewY < margin) panY = (1f - viewY / margin) * maxStep;
        else if (viewY > vh - margin) panY = -((viewY - (vh - margin)) / margin) * maxStep;

        if (panX != 0f || panY != 0f)
            applyLocalScaleAndPan(1f, viewX, viewY, panX, panY);
    }

    void HideSystemPointer()
    {
        if (systemPointerHidden) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            stageView.PointerIcon = PointerIcon.GetSystemIcon(context, PointerIconType.Null);
            systemPointerHidden = true;
        }
    }

    void RestoreSystemPointer()
    {
        if (!systemPointerHidden) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            stageView.PointerIcon = null;
            systemPointerHidden = false;
        }
    }
}
